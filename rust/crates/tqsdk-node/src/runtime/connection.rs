use std::time::{Duration, Instant};

use serde_json::Value;
use tokio::sync::mpsc;
use tqsdk_domain::{MarketDataPatch, TradePatch};
use tqsdk_ipc::{
    CommandAckBody, ConnectOptions, Frame, FrameType, GatewayEventBody, GatewayEventKind,
    HeartbeatBody, HelloAckBody, HelloBody, IpcConnection, IpcError, IpcOutbound, IpcWriter,
    ResumeAckBody, ResumeBody, ServiceResponse, StreamMeta, SubscribeAckBody, decode_body,
    protocol::PROTOCOL_VERSION, protocol::ROLE_GATEWAY, protocol::ROLE_NODE,
};
use tqsdk_serve::{ActorHandle, StatusUpdate};

use super::desired::DesiredSubscriptions;
use super::pending::PendingReplies;
use super::tracker::StreamTracker;
use crate::config::IpcRuntimeConfig;

pub(crate) struct ConnectionOutcome {
    pub(crate) established: bool,
    pub(crate) error: Option<String>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum SessionPhase {
    Handshaking,
    Resuming,
    Ready,
}

pub(crate) async fn run_connection(
    config: &IpcRuntimeConfig,
    actor: &ActorHandle,
    outbound: &mut mpsc::UnboundedReceiver<IpcOutbound>,
    desired: &mut DesiredSubscriptions,
    md_tracker: &mut StreamTracker,
    td_tracker: &mut StreamTracker,
) -> ConnectionOutcome {
    let options = ConnectOptions {
        transport: config.transport.clone(),
        encoding: config.encoding,
        tls: config.tls.clone(),
    };
    tracing::debug!(
        transport = ?config.transport,
        encoding = ?config.encoding,
        tls = config.tls.is_some(),
        "connecting IPC gateway"
    );
    let mut connection = match IpcConnection::connect(&options).await {
        Ok(connection) => connection,
        Err(error) => {
            return ConnectionOutcome {
                established: false,
                error: Some(format!("connect failed: {error}")),
            };
        }
    };
    tracing::info!("IPC transport connected");
    actor.status(StatusUpdate::Connecting).await.ok();
    let hello = HelloBody {
        version: PROTOCOL_VERSION,
        role: ROLE_NODE.to_string(),
        name: config.name.clone(),
        gateway_id: String::new(),
        controller_id: config.controller_id.clone(),
        md_present: None,
        td_present: None,
    };
    tracing::debug!(name = %hello.name, version = hello.version, "sending IPC hello");
    if let Err(error) = connection.send(FrameType::Hello, &hello).await {
        return ConnectionOutcome {
            established: false,
            error: Some(format!("send hello: {error}")),
        };
    }

    // A dedicated reader task owns the read half so select! branches can never
    // cancel a partially-read frame.
    let (mut reader, writer) = connection.split();
    let (frame_tx, mut frame_rx) = mpsc::channel(32);
    let reader_task = tokio::spawn(async move {
        loop {
            match reader.recv().await {
                Ok(frame) => {
                    if frame_tx.send(frame).await.is_err() {
                        break;
                    }
                }
                Err(error) => {
                    tracing::debug!(%error, "node IPC reader stopped");
                    break;
                }
            }
        }
    });

    let mut pending = PendingReplies::default();
    let mut session = SessionContext {
        config,
        actor,
        writer,
        desired,
        sent: DesiredSubscriptions::default(),
        phase: SessionPhase::Handshaking,
        sync_initiated: false,
        pending: &mut pending,
        md_tracker,
        td_tracker,
        last_rx: Instant::now(),
    };
    let result = session_loop(&mut session, &mut frame_rx, outbound).await;
    let established = session.phase == SessionPhase::Ready;
    reader_task.abort();
    let _ = reader_task.await;
    pending.fail_all(
        result
            .as_ref()
            .err()
            .map(String::as_str)
            .unwrap_or("ipc disconnected"),
    );
    let error = result.err();
    ConnectionOutcome { established, error }
}

struct SessionContext<'a> {
    config: &'a IpcRuntimeConfig,
    actor: &'a ActorHandle,
    writer: IpcWriter,
    desired: &'a mut DesiredSubscriptions,
    sent: DesiredSubscriptions,
    phase: SessionPhase,
    sync_initiated: bool,
    pending: &'a mut PendingReplies,
    md_tracker: &'a mut StreamTracker,
    td_tracker: &'a mut StreamTracker,
    last_rx: Instant,
}

async fn session_loop(
    session: &mut SessionContext<'_>,
    frame_rx: &mut mpsc::Receiver<Frame>,
    outbound: &mut mpsc::UnboundedReceiver<IpcOutbound>,
) -> Result<(), String> {
    let heartbeat_period = session
        .config
        .heartbeat_interval
        .max(Duration::from_millis(1));
    let mut heartbeat = tokio::time::interval_at(
        tokio::time::Instant::now() + heartbeat_period,
        heartbeat_period,
    );
    heartbeat.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
    let handshake_deadline = tokio::time::Instant::now() + session.config.handshake_timeout;

    loop {
        let heartbeat_deadline =
            tokio::time::Instant::from_std(session.last_rx + session.config.heartbeat_timeout);
        tokio::select! {
            frame = frame_rx.recv() => {
                let Some(frame) = frame else {
                    return Err("IPC reader closed".to_string());
                };
                session.last_rx = Instant::now();
                if session.handle_frame(&frame).await? {
                    return Ok(());
                }
            }
            item = outbound.recv() => {
                if let Some(item) = item {
                    session.handle_outbound(item).await?;
                }
            }
            _ = heartbeat.tick() => {
                if session.phase != SessionPhase::Handshaking {
                    session.writer.send(FrameType::Heartbeat, &HeartbeatBody {})
                        .await
                        .map_err(|error| format!("send heartbeat: {error}"))?;
                }
                if session.last_rx.elapsed() > session.config.heartbeat_timeout {
                    return Err("ipc heartbeat timeout".to_string());
                }
            }
            _ = tokio::time::sleep_until(handshake_deadline), if session.phase == SessionPhase::Handshaking => {
                return Err("ipc handshake timeout".to_string());
            }
            _ = tokio::time::sleep_until(heartbeat_deadline) => {
                return Err("ipc heartbeat timeout".to_string());
            }
        }
    }
}

fn tracker_counters(tracker: &StreamTracker) -> (u64, u64, u64) {
    (tracker.duplicates, tracker.gaps, tracker.epoch_changes)
}

impl SessionContext<'_> {
    async fn report_ipc_stats(&mut self) {
        self.actor
            .status(StatusUpdate::IpcStats {
                md_duplicates: self.md_tracker.duplicates,
                td_duplicates: self.td_tracker.duplicates,
                md_gaps: self.md_tracker.gaps,
                td_gaps: self.td_tracker.gaps,
                md_epoch_changes: self.md_tracker.epoch_changes,
                td_epoch_changes: self.td_tracker.epoch_changes,
            })
            .await
            .ok();
    }

    async fn handle_frame(&mut self, frame: &Frame) -> Result<bool, String> {
        tracing::trace!(frame_type = ?frame.frame_type, bytes = frame.payload.len(), "IPC frame received");
        match frame.frame_type {
            FrameType::Hello => {
                let hello: HelloBody =
                    decode_body(frame).map_err(|error| format!("decode hello: {error}"))?;
                let identity_ok = self.config.gateway_id.is_empty()
                    || hello.gateway_id.is_empty()
                    || hello.gateway_id == self.config.gateway_id;
                let ok =
                    hello.version == PROTOCOL_VERSION && hello.role == ROLE_GATEWAY && identity_ok;
                self.writer
                    .send(
                        FrameType::HelloAck,
                        &HelloAckBody {
                            ok,
                            error: if ok {
                                String::new()
                            } else if !identity_ok {
                                "gateway identity mismatch".to_string()
                            } else {
                                "role/version mismatch".to_string()
                            },
                            gateway_id: hello.gateway_id.clone(),
                            controller_id: self.config.controller_id.clone(),
                            md_present: None,
                            td_present: None,
                        },
                    )
                    .await
                    .map_err(|error| format!("send hello ack: {error}"))?;
                if !ok {
                    return Err("gateway hello rejected".to_string());
                }
                if !self.sync_initiated {
                    tracing::info!(
                        peer = %hello.name,
                        version = hello.version,
                        "IPC hello accepted"
                    );
                    self.begin_sync().await?;
                }
            }
            FrameType::HelloAck => {
                let ack: HelloAckBody =
                    decode_body(frame).map_err(|error| format!("decode hello ack: {error}"))?;
                if !ack.ok {
                    return Err(format!("gateway rejected hello: {}", ack.error));
                }
                if !self.sync_initiated {
                    tracing::info!("IPC hello acknowledged");
                    self.begin_sync().await?;
                }
            }
            FrameType::ResumeAck => {
                let ack: ResumeAckBody =
                    decode_body(frame).map_err(|error| format!("decode resume ack: {error}"))?;
                if !ack.error.is_empty()
                    && (self.md_tracker.is_initialized() || self.td_tracker.is_initialized())
                {
                    tracing::warn!(
                        epoch = %ack.epoch,
                        error = %ack.error,
                        "IPC resume rejected; gateway will resync"
                    );
                } else {
                    tracing::debug!(
                        epoch = %ack.epoch,
                        md_from = ack.md_from_seq,
                        td_from = ack.td_from_seq,
                        td_snapshot = ack.td_snapshot_required,
                        error = %ack.error,
                        "IPC resume acknowledged"
                    );
                }
                self.phase = SessionPhase::Ready;
                let md_reset_required = ack.md_reset_required;
                self.actor
                    .status(StatusUpdate::ResumeAck {
                        epoch: ack.epoch,
                        md_from_seq: ack.md_from_seq,
                        td_from_seq: ack.td_from_seq,
                        td_snapshot_required: ack.td_snapshot_required,
                        error: ack.error,
                    })
                    .await
                    .ok();
                if md_reset_required {
                    let body = self.sent.body();
                    if !body.symbols.is_empty() || !body.klines.is_empty() {
                        tracing::warn!(
                            symbols = body.symbols.len(),
                            klines = body.klines.len(),
                            "IPC market replay incomplete; forcing full resubscription"
                        );
                        let mut release = body.clone();
                        release.release = true;
                        self.writer
                            .send(FrameType::Subscribe, &release)
                            .await
                            .map_err(|error| format!("send resync release: {error}"))?;
                        self.writer
                            .send(FrameType::Subscribe, &body)
                            .await
                            .map_err(|error| format!("send resync subscribe: {error}"))?;
                    }
                }
                // Any subscription changes requested while resuming are sent
                // as minimal deltas now that the session is ready.
                for patch in self.desired.reconcile(&self.sent) {
                    tracing::debug!(
                        symbols = patch.symbols.len(),
                        klines = patch.klines.len(),
                        release = patch.release,
                        "IPC resume subscription delta"
                    );
                    self.writer
                        .send(FrameType::Subscribe, &patch)
                        .await
                        .map_err(|error| format!("send subscription delta: {error}"))?;
                    self.sent.apply(patch);
                }
            }
            FrameType::Heartbeat => {
                self.writer
                    .send(FrameType::HeartbeatAck, &HeartbeatBody {})
                    .await
                    .map_err(|error| format!("send heartbeat ack: {error}"))?;
            }
            FrameType::HeartbeatAck => {}
            FrameType::MarketDataPush => {
                let value = frame
                    .decode_json()
                    .map_err(|error| format!("decode market data push: {error}"))?;
                let meta = stream_meta(&value);
                let before = tracker_counters(self.md_tracker);
                let accepted = self.md_tracker.observe(&meta);
                if tracker_counters(self.md_tracker) != before {
                    self.report_ipc_stats().await;
                }
                if !accepted {
                    return Ok(false);
                }
                tracing::debug!(seq = meta.seq, "IPC market data pushed");
                self.actor
                    .apply_market(MarketDataPatch::from_value(&value["data"]))
                    .await
                    .map_err(|_| "node actor unavailable".to_string())?;
                self.actor
                    .status(StatusUpdate::MarketFrame { seq: meta.seq })
                    .await
                    .ok();
            }
            FrameType::TradePush => {
                let value = frame
                    .decode_json()
                    .map_err(|error| format!("decode trade push: {error}"))?;
                let meta = stream_meta(&value);
                let before = tracker_counters(self.td_tracker);
                let accepted = self.td_tracker.observe(&meta);
                if tracker_counters(self.td_tracker) != before {
                    self.report_ipc_stats().await;
                }
                if !accepted {
                    return Ok(false);
                }
                tracing::debug!(seq = meta.seq, "IPC trade pushed");
                self.actor
                    .apply_trade(TradePatch::from_value(&value["data"]), false)
                    .await
                    .map_err(|_| "node actor unavailable".to_string())?;
                self.actor
                    .status(StatusUpdate::TradeFrame {
                        seq: meta.seq,
                        ready: true,
                    })
                    .await
                    .ok();
            }
            FrameType::TradeSnapshot => {
                let value = frame
                    .decode_json()
                    .map_err(|error| format!("decode trade snapshot: {error}"))?;
                let meta = stream_meta(&value);
                let before = tracker_counters(self.td_tracker);
                let accepted = self.td_tracker.observe(&meta);
                if tracker_counters(self.td_tracker) != before {
                    self.report_ipc_stats().await;
                }
                if !accepted {
                    return Ok(false);
                }
                let ready = value.get("ready").and_then(Value::as_bool).unwrap_or(true);
                tracing::debug!(seq = meta.seq, ready, "IPC trade snapshot");
                if ready {
                    self.actor
                        .apply_trade(TradePatch::from_value(&value["data"]), true)
                        .await
                        .map_err(|_| "node actor unavailable".to_string())?;
                    self.actor
                        .status(StatusUpdate::TradeFrame {
                            seq: meta.seq,
                            ready: true,
                        })
                        .await
                        .ok();
                } else {
                    // Status-only snapshots carry no state to apply. Keep the
                    // last known account/positions while marking TD not ready.
                    let phase = value
                        .get("status")
                        .and_then(Value::as_str)
                        .unwrap_or("login");
                    let expected_disconnect =
                        phase == "disconnected" && ctp_expected_disconnect_now();
                    self.actor
                        .status(StatusUpdate::TradeState {
                            seq: meta.seq,
                            ready: false,
                            phase: phase.to_string(),
                            expected_disconnect,
                        })
                        .await
                        .ok();
                }
            }
            FrameType::GatewayEvent => {
                let event: GatewayEventBody =
                    decode_body(frame).map_err(|error| format!("decode gateway event: {error}"))?;
                if matches!(
                    event.kind,
                    GatewayEventKind::Disconnected | GatewayEventKind::Error
                ) {
                    tracing::warn!(kind = ?event.kind, text = %event.text, "gateway event");
                    self.actor
                        .status(StatusUpdate::Disconnected { error: event.text })
                        .await
                        .ok();
                }
            }
            FrameType::SubscribeAck => {
                let ack: SubscribeAckBody =
                    decode_body(frame).map_err(|error| format!("decode subscribe ack: {error}"))?;
                if !ack.ok {
                    tracing::warn!(error = %ack.error, "IPC subscribe rejected");
                }
            }
            FrameType::CommandAck => {
                let ack: CommandAckBody =
                    decode_body(frame).map_err(|error| format!("decode command ack: {error}"))?;
                if let Some(reply) = self.pending.commands.remove(&ack.order_id) {
                    let _ = reply.send(Ok(ack));
                } else {
                    tracing::warn!(order_id = %ack.order_id, "unmatched command ack");
                }
            }
            FrameType::ServiceResponse => {
                let response: ServiceResponse = decode_body(frame)
                    .map_err(|error| format!("decode service response: {error}"))?;
                if let Some(reply) = self.pending.services.remove(&response.rid) {
                    let _ = reply.send(Ok(response));
                } else {
                    tracing::warn!(rid = response.rid, "unmatched service response");
                }
            }
            FrameType::Goodbye => return Ok(true),
            other => tracing::debug!(?other, "ignoring unexpected node IPC frame"),
        }
        Ok(false)
    }

    async fn begin_sync(&mut self) -> Result<(), String> {
        self.sync_initiated = true;
        self.sent = self.desired.clone();
        let body = self.sent.body();
        if !body.symbols.is_empty() || !body.klines.is_empty() {
            tracing::debug!(
                symbols = body.symbols.len(),
                klines = body.klines.len(),
                "IPC initial subscription sent before resume"
            );
            self.writer
                .send(FrameType::Subscribe, &body)
                .await
                .map_err(|error| format!("send initial subscribe: {error}"))?;
        }
        let epoch = if !self.md_tracker.epoch.is_empty() {
            self.md_tracker.epoch.clone()
        } else {
            self.td_tracker.epoch.clone()
        };
        let resume = ResumeBody {
            epoch,
            md_next_seq: self.md_tracker.next_seq(),
            td_next_seq: self.td_tracker.next_seq().max(1),
        };
        self.writer
            .send(FrameType::Resume, &resume)
            .await
            .map_err(|error| format!("send resume: {error}"))?;
        self.phase = SessionPhase::Resuming;
        Ok(())
    }

    async fn handle_outbound(&mut self, item: IpcOutbound) -> Result<(), String> {
        match item {
            IpcOutbound::Subscribe(body) => {
                self.desired.apply(body.clone());
                if self.phase == SessionPhase::Ready {
                    tracing::debug!(
                        symbols = body.symbols.len(),
                        klines = body.klines.len(),
                        release = body.release,
                        "IPC outbound subscription"
                    );
                    self.writer
                        .send(FrameType::Subscribe, &body)
                        .await
                        .map_err(|error| format!("send subscribe: {error}"))?;
                    self.sent.apply(body);
                } else {
                    tracing::debug!(
                        symbols = body.symbols.len(),
                        klines = body.klines.len(),
                        release = body.release,
                        "IPC subscription buffered until resume completes"
                    );
                }
            }
            IpcOutbound::Command { body, reply } => {
                if self.phase == SessionPhase::Handshaking {
                    let _ = reply.send(Err(IpcError::Closed(
                        "ipc handshake incomplete".to_string(),
                    )));
                    return Ok(());
                }
                let rid = body.rid().to_string();
                if self.pending.commands.contains_key(&rid) {
                    let _ = reply.send(Err(IpcError::Protocol(format!(
                        "duplicate request rid '{rid}'"
                    ))));
                    return Ok(());
                }
                self.pending.commands.insert(rid, reply);
                self.writer
                    .send(FrameType::Command, &body)
                    .await
                    .map_err(|error| format!("send command: {error}"))?;
            }
            IpcOutbound::Service { body, reply } => {
                if self.phase == SessionPhase::Handshaking {
                    let _ = reply.send(Err(IpcError::Closed(
                        "ipc handshake incomplete".to_string(),
                    )));
                    return Ok(());
                }
                if self.pending.services.contains_key(&body.rid) {
                    let _ = reply.send(Err(IpcError::Protocol(format!(
                        "duplicate service rid {}",
                        body.rid
                    ))));
                    return Ok(());
                }
                let rid = body.rid;
                self.pending.services.insert(rid, reply);
                self.writer
                    .send(FrameType::ServiceRequest, &body)
                    .await
                    .map_err(|error| format!("send service request: {error}"))?;
            }
        }
        Ok(())
    }
}

/// Approximate whether the current China Standard Time falls outside futures
/// trading sessions, where a CTP front disconnect is expected (nightly close,
/// settlement window, weekend/holiday). This only affects the reported
/// `expected_disconnect` hint; it never suppresses recovery attempts.
fn ctp_expected_disconnect_now() -> bool {
    const CST_OFFSET_SECS: i64 = 8 * 3600;
    let secs = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|duration| duration.as_secs() as i64)
        .unwrap_or(0)
        + CST_OFFSET_SECS;
    let days = secs.div_euclid(86_400);
    let minutes = secs.rem_euclid(86_400) / 60;
    // 1970-01-01 was Thursday; 0=Monday .. 6=Sunday.
    let weekday = (days + 3).rem_euclid(7);
    let in_session = match weekday {
        5 => minutes < 2 * 60 + 30, // Saturday early hours belong to Friday night
        6 => false,                 // Sunday
        _ => {
            (9 * 60..=11 * 60 + 30).contains(&minutes)
                || (13 * 60 + 30..=15 * 60).contains(&minutes)
                || minutes >= 21 * 60
                || minutes <= 2 * 60 + 30
        }
    };
    !in_session
}

fn stream_meta(value: &Value) -> StreamMeta {
    let Some(meta) = value.get("meta").and_then(Value::as_object) else {
        return StreamMeta::default();
    };
    StreamMeta {
        epoch: meta
            .get("epoch")
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string(),
        seq: meta.get("seq").and_then(Value::as_u64).unwrap_or(0),
    }
}
