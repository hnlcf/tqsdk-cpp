use std::collections::{BTreeMap, BTreeSet};
use std::time::{Duration, Instant};

use serde_json::Value;
use tokio::sync::{mpsc, mpsc::UnboundedReceiver, oneshot};
use tqsdk_domain::{MarketDataPatch, TradePatch};
use tqsdk_ipc::{
    CommandAckBody, ConnectOptions, Frame, FrameType, GatewayEventBody, GatewayEventKind,
    HeartbeatBody, HelloAckBody, HelloBody, IpcConnection, IpcError, IpcOutbound, IpcWriter,
    KlineSub, ResumeAckBody, ResumeBody, ServiceResponse, StreamMeta, SubscribeBody, decode_body,
    protocol::PROTOCOL_VERSION, protocol::ROLE_GATEWAY, protocol::ROLE_NODE,
};
use tqsdk_serve::{ActorHandle, StatusUpdate};

use crate::config::IpcRuntimeConfig;

#[derive(Debug, Default)]
struct DesiredSubscriptions {
    symbols: BTreeSet<String>,
    klines: BTreeMap<(String, i64), i32>,
}

impl DesiredSubscriptions {
    fn apply(&mut self, body: SubscribeBody) {
        if body.release {
            for symbol in body.symbols {
                self.symbols.remove(&symbol);
            }
            for kline in body.klines {
                self.klines.remove(&(kline.symbol, kline.duration_ns));
            }
            return;
        }
        for symbol in body.symbols {
            if !symbol.is_empty() {
                self.symbols.insert(symbol);
            }
        }
        for kline in body.klines {
            if !kline.symbol.is_empty() && kline.duration_ns > 0 {
                self.klines
                    .insert((kline.symbol, kline.duration_ns), kline.view_width.max(200));
            }
        }
    }

    fn body(&self) -> SubscribeBody {
        SubscribeBody {
            symbols: self.symbols.iter().cloned().collect(),
            klines: self
                .klines
                .iter()
                .map(|((symbol, duration_ns), view_width)| KlineSub {
                    symbol: symbol.clone(),
                    duration_ns: *duration_ns,
                    view_width: *view_width,
                })
                .collect(),
            release: false,
        }
    }
}

#[derive(Debug, Default, Clone)]
struct StreamTracker {
    epoch: String,
    next: u64,
    initialized: bool,
    gaps: u64,
}

impl StreamTracker {
    fn observe(&mut self, meta: &StreamMeta) -> bool {
        if meta.seq == 0 {
            return true;
        }
        if !self.initialized || meta.epoch != self.epoch {
            self.epoch = meta.epoch.clone();
            self.next = meta.seq.saturating_add(1);
            self.initialized = true;
            return true;
        }
        if meta.seq < self.next {
            return false;
        }
        if meta.seq > self.next {
            self.gaps = self.gaps.saturating_add(1);
            tracing::warn!(expected = self.next, received = meta.seq, "IPC stream gap");
        }
        self.next = meta.seq.saturating_add(1);
        true
    }

    fn next_seq(&self) -> u64 {
        if self.initialized { self.next } else { 0 }
    }
}

pub async fn run_ipc(
    config: IpcRuntimeConfig,
    actor: ActorHandle,
    mut outbound: UnboundedReceiver<IpcOutbound>,
) {
    let mut desired = DesiredSubscriptions::default();
    // Preload subscriptions survive a gateway restart even if the actor's
    // initial outbound message was drained before the first connection.
    for symbol in &actor.settings().symbols {
        desired.symbols.insert(symbol.clone());
    }
    let mut md_tracker = StreamTracker::default();
    let mut td_tracker = StreamTracker::default();
    let mut backoff = Duration::from_millis(200);
    tracing::info!(
        name = %config.name,
        transport = ?config.transport,
        encoding = ?config.encoding,
        tls = config.tls.is_some(),
        "IPC runtime starting"
    );

    loop {
        while let Ok(item) = outbound.try_recv() {
            match item {
                IpcOutbound::Subscribe(body) => desired.apply(body),
                IpcOutbound::Command { reply, .. } => {
                    let _ = reply.send(Err(IpcError::Closed("ipc disconnected".to_string())));
                }
                IpcOutbound::Service { reply, .. } => {
                    let _ = reply.send(Err(IpcError::Closed("ipc disconnected".to_string())));
                }
            }
        }
        match run_connection(
            &config,
            &actor,
            &mut outbound,
            &mut desired,
            &mut md_tracker,
            &mut td_tracker,
        )
        .await
        {
            Ok(()) => tracing::info!("IPC connection closed"),
            Err(error) => tracing::warn!(%error, "IPC connection error"),
        }
        actor
            .status(StatusUpdate::Disconnected {
                error: "ipc disconnected".to_string(),
            })
            .await
            .ok();
        tokio::time::sleep(backoff).await;
        backoff = (backoff * 2).min(Duration::from_secs(5));
    }
}

#[derive(Default)]
struct PendingReplies {
    commands: BTreeMap<String, oneshot::Sender<Result<CommandAckBody, IpcError>>>,
    services: BTreeMap<u64, oneshot::Sender<Result<ServiceResponse, IpcError>>>,
}

async fn run_connection(
    config: &IpcRuntimeConfig,
    actor: &ActorHandle,
    outbound: &mut UnboundedReceiver<IpcOutbound>,
    desired: &mut DesiredSubscriptions,
    md_tracker: &mut StreamTracker,
    td_tracker: &mut StreamTracker,
) -> Result<(), String> {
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
    let mut connection = IpcConnection::connect(&options)
        .await
        .map_err(|error| format!("connect failed: {error}"))?;
    tracing::info!("IPC transport connected");
    actor.status(StatusUpdate::Connecting).await.ok();
    let hello = HelloBody {
        version: PROTOCOL_VERSION,
        role: ROLE_NODE.to_string(),
        name: config.name.clone(),
    };
    tracing::debug!(name = %hello.name, version = hello.version, "sending IPC hello");
    connection
        .send(FrameType::Hello, &hello)
        .await
        .map_err(|error| format!("send hello: {error}"))?;

    let mut pending = PendingReplies::default();
    let mut handshake = false;
    let handshake_started = Instant::now();
    let mut last_rx = Instant::now();
    let heartbeat_period = config.heartbeat_interval.max(Duration::from_millis(1));
    let mut heartbeat = tokio::time::interval_at(
        tokio::time::Instant::now() + heartbeat_period,
        heartbeat_period,
    );
    heartbeat.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);

    // Same cancellation-safety rule as the gateway: a dedicated reader task
    // owns the read half so select! can never discard a partially-read frame.
    let (mut reader, mut writer) = connection.split();
    let (frame_tx, mut frame_rx) = mpsc::channel(32);
    let _reader_task = tokio::spawn(async move {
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

    loop {
        tokio::select! {
            frame = frame_rx.recv() => {
                let Some(frame) = frame else {
                    return Err("IPC reader closed".to_string());
                };
                last_rx = Instant::now();
                let mut context = FrameContext {
                    handshake: &mut handshake,
                    desired,
                    md_tracker,
                    td_tracker,
                    pending: &mut pending,
                };
                if handle_frame(&mut writer, actor, &frame, &mut context).await? {
                    return Ok(());
                }
            }
            item = outbound.recv() => {
                if let Some(item) = item {
                    match item {
                        IpcOutbound::Subscribe(body) => {
                            tracing::debug!(
                                symbols = body.symbols.len(),
                                klines = body.klines.len(),
                                release = body.release,
                                handshake,
                                "IPC outbound subscription"
                            );
                            desired.apply(body.clone());
                            if handshake {
                                writer.send(FrameType::Subscribe, &body).await
                                    .map_err(|error| format!("send subscribe: {error}"))?;
                            }
                        }
                        IpcOutbound::Command { body, reply } => {
                            if !handshake {
                                let _ = reply.send(Err(IpcError::Closed(
                                    "ipc handshake incomplete".to_string(),
                                )));
                                continue;
                            }
                            pending.commands.insert(body.rid().to_string(), reply);
                            writer.send(FrameType::Command, &body).await
                                .map_err(|error| format!("send command: {error}"))?;
                        }
                        IpcOutbound::Service { body, reply } => {
                            if !handshake {
                                let _ = reply.send(Err(IpcError::Closed(
                                    "ipc handshake incomplete".to_string(),
                                )));
                                continue;
                            }
                            pending.services.insert(body.rid, reply);
                            writer.send(FrameType::ServiceRequest, &body).await
                                .map_err(|error| format!("send service request: {error}"))?;
                        }
                    }
                }
            }
            _ = heartbeat.tick() => {
                if handshake {
                    writer.send(FrameType::Heartbeat, &HeartbeatBody {}).await
                        .map_err(|error| format!("send heartbeat: {error}"))?;
                }
                if !handshake && handshake_started.elapsed() > config.handshake_timeout {
                    return Err("ipc handshake timeout".to_string());
                }
                if last_rx.elapsed() > config.heartbeat_timeout {
                    return Err("ipc heartbeat timeout".to_string());
                }
            }
        }
    }
}

async fn send_resume(
    connection: &mut IpcWriter,
    md_tracker: &StreamTracker,
    td_tracker: &StreamTracker,
) -> Result<(), String> {
    let epoch = if !md_tracker.epoch.is_empty() {
        md_tracker.epoch.clone()
    } else {
        td_tracker.epoch.clone()
    };
    let body = ResumeBody {
        epoch,
        md_next_seq: md_tracker.next_seq(),
        td_next_seq: td_tracker.next_seq().max(1),
    };
    connection
        .send(FrameType::Resume, &body)
        .await
        .map_err(|error| format!("send resume: {error}"))
}

struct FrameContext<'a> {
    handshake: &'a mut bool,
    desired: &'a DesiredSubscriptions,
    md_tracker: &'a mut StreamTracker,
    td_tracker: &'a mut StreamTracker,
    pending: &'a mut PendingReplies,
}

async fn handle_frame(
    connection: &mut IpcWriter,
    actor: &ActorHandle,
    frame: &Frame,
    context: &mut FrameContext<'_>,
) -> Result<bool, String> {
    let handshake = &mut *context.handshake;
    let desired = context.desired;
    let md_tracker = &mut *context.md_tracker;
    let td_tracker = &mut *context.td_tracker;
    let pending = &mut *context.pending;
    tracing::trace!(frame_type = ?frame.frame_type, bytes = frame.payload.len(), "IPC frame received");
    match frame.frame_type {
        FrameType::Hello => {
            let hello: HelloBody =
                decode_body(frame).map_err(|error| format!("decode hello: {error}"))?;
            let ok = hello.version == PROTOCOL_VERSION && hello.role == ROLE_GATEWAY;
            connection
                .send(
                    FrameType::HelloAck,
                    &HelloAckBody {
                        ok,
                        error: if ok {
                            String::new()
                        } else {
                            "role/version mismatch".to_string()
                        },
                    },
                )
                .await
                .map_err(|error| format!("send hello ack: {error}"))?;
            if !ok {
                return Err("gateway hello rejected".to_string());
            }
            if !*handshake {
                *handshake = true;
                tracing::info!(
                    peer = %hello.name,
                    version = hello.version,
                    "IPC hello accepted"
                );
                send_resume(connection, md_tracker, td_tracker).await?;
            }
        }
        FrameType::HelloAck => {
            let ack: HelloAckBody =
                decode_body(frame).map_err(|error| format!("decode hello ack: {error}"))?;
            if !ack.ok {
                return Err(format!("gateway rejected hello: {}", ack.error));
            }
            if !*handshake {
                *handshake = true;
                tracing::info!("IPC hello acknowledged");
                send_resume(connection, md_tracker, td_tracker).await?;
            }
        }
        FrameType::ResumeAck => {
            let ack: ResumeAckBody =
                decode_body(frame).map_err(|error| format!("decode resume ack: {error}"))?;
            if !ack.error.is_empty() && (md_tracker.initialized || td_tracker.initialized) {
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
            actor
                .status(StatusUpdate::ResumeAck {
                    epoch: ack.epoch,
                    md_from_seq: ack.md_from_seq,
                    td_from_seq: ack.td_from_seq,
                    td_snapshot_required: ack.td_snapshot_required,
                    error: ack.error,
                })
                .await
                .ok();
            let body = desired.body();
            tracing::debug!(
                symbols = body.symbols.len(),
                klines = body.klines.len(),
                "IPC resync subscription"
            );
            if !body.symbols.is_empty() || !body.klines.is_empty() {
                connection
                    .send(FrameType::Subscribe, &body)
                    .await
                    .map_err(|error| format!("send resync subscribe: {error}"))?;
                tracing::debug!("IPC resync subscribe sent");
            }
        }
        FrameType::Heartbeat => {
            connection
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
            if !md_tracker.observe(&meta) {
                return Ok(false);
            }
            tracing::debug!(seq = meta.seq, "IPC market data pushed");
            actor
                .apply_market(MarketDataPatch::from_value(&value["data"]))
                .await
                .map_err(|_| "node actor unavailable".to_string())?;
            actor
                .status(StatusUpdate::MarketFrame { seq: meta.seq })
                .await
                .ok();
        }
        FrameType::TradePush => {
            let value = frame
                .decode_json()
                .map_err(|error| format!("decode trade push: {error}"))?;
            let meta = stream_meta(&value);
            if !td_tracker.observe(&meta) {
                return Ok(false);
            }
            tracing::debug!(seq = meta.seq, "IPC trade pushed");
            actor
                .apply_trade(TradePatch::from_value(&value["data"]), false)
                .await
                .map_err(|_| "node actor unavailable".to_string())?;
            actor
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
            if !td_tracker.observe(&meta) {
                return Ok(false);
            }
            let ready = value.get("ready").and_then(Value::as_bool).unwrap_or(true);
            tracing::debug!(seq = meta.seq, ready, "IPC trade snapshot");
            actor
                .apply_trade(TradePatch::from_value(&value["data"]), true)
                .await
                .map_err(|_| "node actor unavailable".to_string())?;
            actor
                .status(StatusUpdate::TradeFrame {
                    seq: meta.seq,
                    ready,
                })
                .await
                .ok();
        }
        FrameType::GatewayEvent => {
            let event: GatewayEventBody =
                decode_body(frame).map_err(|error| format!("decode gateway event: {error}"))?;
            if matches!(
                event.kind,
                GatewayEventKind::Disconnected | GatewayEventKind::Error
            ) {
                tracing::warn!(kind = ?event.kind, text = %event.text, "gateway event");
                actor
                    .status(StatusUpdate::Disconnected { error: event.text })
                    .await
                    .ok();
            }
        }
        FrameType::SubscribeAck => {
            let value = frame
                .decode_json()
                .map_err(|error| format!("decode subscribe ack: {error}"))?;
            if !value.get("ok").and_then(Value::as_bool).unwrap_or(false) {
                let error = value.get("error").and_then(Value::as_str).unwrap_or("");
                tracing::warn!(%error, "IPC subscribe rejected");
            }
        }
        FrameType::CommandAck => {
            let ack: CommandAckBody =
                decode_body(frame).map_err(|error| format!("decode command ack: {error}"))?;
            if let Some(reply) = pending.commands.remove(&ack.order_id) {
                let _ = reply.send(Ok(ack));
            } else {
                tracing::warn!(order_id = %ack.order_id, "unmatched command ack");
            }
        }
        FrameType::ServiceResponse => {
            let response: ServiceResponse =
                decode_body(frame).map_err(|error| format!("decode service response: {error}"))?;
            if let Some(reply) = pending.services.remove(&response.rid) {
                let _ = reply.send(Ok(response));
            } else {
                tracing::warn!(rid = response.rid, "unmatched service response");
            }
        }
        FrameType::Goodbye => return Ok(true),
        _ => {}
    }
    Ok(false)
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

#[cfg(test)]
mod tests {
    use super::*;
    use tqsdk_ipc::{KlineSub, StreamMeta, SubscribeBody};

    fn kline(symbol: &str, duration_ns: i64, view_width: i32) -> KlineSub {
        KlineSub {
            symbol: symbol.to_string(),
            duration_ns,
            view_width,
        }
    }

    #[test]
    fn desired_subscriptions_merge_release_and_emit_sorted() {
        let mut desired = DesiredSubscriptions::default();
        desired.apply(SubscribeBody {
            symbols: vec![
                "SHFE.rb2701".to_string(),
                String::new(),
                "SHFE.ag2701".to_string(),
            ],
            klines: vec![
                kline("SHFE.rb2701", 60_000_000_000, 50),
                kline("", 60_000_000_000, 200),
            ],
            release: false,
        });
        desired.apply(SubscribeBody {
            symbols: vec!["SHFE.rb2701".to_string()],
            klines: vec![kline("SHFE.rb2701", 60_000_000_000, 320)],
            release: false,
        });
        let body = desired.body();
        assert_eq!(body.symbols, vec!["SHFE.ag2701", "SHFE.rb2701"]);
        assert_eq!(body.klines.len(), 1);
        assert_eq!(body.klines[0].view_width, 320);
        assert!(!body.release);

        desired.apply(SubscribeBody {
            symbols: vec!["SHFE.ag2701".to_string()],
            klines: vec![kline("SHFE.rb2701", 60_000_000_000, 200)],
            release: true,
        });
        let body = desired.body();
        assert_eq!(body.symbols, vec!["SHFE.rb2701"]);
        assert!(body.klines.is_empty());
    }

    #[test]
    fn stream_tracker_ignores_duplicates_and_tracks_reconnects() {
        let mut tracker = StreamTracker::default();
        assert!(tracker.observe(&StreamMeta::default()));
        assert_eq!(tracker.next_seq(), 0);

        let meta = |epoch: &str, seq: u64| StreamMeta {
            epoch: epoch.to_string(),
            seq,
        };
        assert!(tracker.observe(&meta("epoch-a", 1)));
        assert_eq!(tracker.next_seq(), 2);
        assert!(!tracker.observe(&meta("epoch-a", 1)));
        assert!(tracker.observe(&meta("epoch-a", 0)));
        assert_eq!(tracker.next_seq(), 2);
        assert!(tracker.observe(&meta("epoch-a", 2)));
        assert_eq!(tracker.next_seq(), 3);
        assert_eq!(tracker.gaps, 0);
        assert!(tracker.observe(&meta("epoch-a", 4)));
        assert_eq!(tracker.gaps, 1);
        assert_eq!(tracker.next_seq(), 5);
        assert!(tracker.observe(&meta("epoch-b", 10)));
        assert_eq!(tracker.epoch, "epoch-b");
        assert_eq!(tracker.next_seq(), 11);
        assert_eq!(tracker.gaps, 1);
    }
}
