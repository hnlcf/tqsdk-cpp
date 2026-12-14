//! Split node IPC runtimes for the shared-MD + per-account-TD topology.
//!
//! The legacy combined runtime lives in `connection.rs`. Here market data is
//! carried by a single connection shared by every account actor, while each
//! trading account has its own TD-only connection.

use std::collections::BTreeMap;
use std::sync::{Arc, RwLock};
use std::time::{Duration, Instant};

use serde::Serialize;
use serde_json::Value;
use tokio::sync::mpsc;
use tqsdk_domain::{MarketDataPatch, TradePatch};
use tqsdk_ipc::{
    CommandAckBody, ConnectOptions, Frame, FrameType, GatewayEventBody, GatewayEventKind,
    HeartbeatBody, HelloAckBody, HelloBody, IpcConnection, IpcError, IpcOutbound, IpcWriter,
    ResumeAckBody, ResumeBody, ServiceResponse, StreamMeta, SubscribeAckBody, decode_body,
    protocol::PROTOCOL_VERSION, protocol::ROLE_GATEWAY, protocol::ROLE_NODE,
};
use tqsdk_serve::{ActorHandle, MarketInbound, StatusUpdate};

use super::desired::DesiredSubscriptions;
use super::pending::PendingReplies;
use super::tracker::StreamTracker;
use crate::config::IpcRuntimeConfig;

const INITIAL_BACKOFF: Duration = Duration::from_millis(200);
const MAX_BACKOFF: Duration = Duration::from_secs(5);

#[derive(Debug, Clone, Default, Serialize)]
pub struct MdRuntimeStatus {
    pub ready: bool,
    pub connected: bool,
    pub seq: u64,
    pub epoch: String,
    pub error: String,
}

#[derive(Clone, Default)]
pub struct MdRuntimeState {
    inner: Arc<RwLock<MdRuntimeStatus>>,
}

impl MdRuntimeState {
    pub fn snapshot(&self) -> MdRuntimeStatus {
        self.inner
            .read()
            .unwrap_or_else(|error| error.into_inner())
            .clone()
    }

    fn update(&self, mutate: impl FnOnce(&mut MdRuntimeStatus)) {
        let mut guard = self
            .inner
            .write()
            .unwrap_or_else(|error| error.into_inner());
        mutate(&mut guard);
    }

    pub fn mark_disconnected(&self, error: &str) {
        self.update(|status| {
            status.ready = false;
            status.connected = false;
            status.error = error.to_string();
        });
    }
}

fn accounts_snapshot(accounts: &Arc<RwLock<BTreeMap<String, ActorHandle>>>) -> Vec<ActorHandle> {
    accounts
        .read()
        .unwrap_or_else(|error| error.into_inner())
        .values()
        .cloned()
        .collect()
}

async fn broadcast_status(
    accounts: &Arc<RwLock<BTreeMap<String, ActorHandle>>>,
    update: StatusUpdate,
) {
    for actor in accounts_snapshot(accounts) {
        let _ = actor.status(update.clone()).await;
    }
}

#[derive(Default)]
struct MarketSubscriptions {
    per_account: BTreeMap<String, DesiredSubscriptions>,
    desired: DesiredSubscriptions,
}

impl MarketSubscriptions {
    fn apply(&mut self, inbound: MarketInbound) {
        match inbound {
            MarketInbound::Subscribe(update) => {
                self.per_account
                    .entry(update.account)
                    .or_default()
                    .apply(update.body);
            }
            MarketInbound::RemoveAccount { account } => {
                self.per_account.remove(&account);
            }
        }
        let mut union = DesiredSubscriptions::default();
        for desired in self.per_account.values() {
            union.merge(desired);
        }
        self.desired = union;
    }
}

pub async fn run_md_ipc(
    config: IpcRuntimeConfig,
    accounts: Arc<RwLock<BTreeMap<String, ActorHandle>>>,
    mut outbound: mpsc::UnboundedReceiver<MarketInbound>,
    state: MdRuntimeState,
) {
    let mut subscriptions = MarketSubscriptions::default();
    let mut tracker = StreamTracker::default();
    let mut backoff = INITIAL_BACKOFF;
    tracing::info!(
        name = %config.name,
        gateway_id = %config.gateway_id,
        transport = ?config.transport,
        "shared market-data IPC runtime starting"
    );
    loop {
        while let Ok(inbound) = outbound.try_recv() {
            subscriptions.apply(inbound);
        }
        let outcome = run_md_connection(
            &config,
            &accounts,
            &mut outbound,
            &mut subscriptions,
            &mut tracker,
            &state,
        )
        .await;
        let reason = outcome
            .error
            .clone()
            .unwrap_or_else(|| "shared market IPC disconnected".to_string());
        if outcome.error.is_some() {
            tracing::warn!(%reason, "shared market IPC connection ended");
        } else {
            tracing::info!("shared market IPC connection closed");
        }
        state.update(|status| {
            status.ready = false;
            status.connected = false;
            status.error = reason.clone();
        });
        broadcast_status(
            &accounts,
            StatusUpdate::MdDisconnected {
                error: reason.clone(),
            },
        )
        .await;
        if outcome.established {
            backoff = INITIAL_BACKOFF;
        } else {
            backoff = (backoff * 2).min(MAX_BACKOFF);
        }
        let sleep = tokio::time::sleep(backoff);
        tokio::pin!(sleep);
        loop {
            tokio::select! {
                _ = &mut sleep => break,
                inbound = outbound.recv() => {
                    if let Some(inbound) = inbound {
                        subscriptions.apply(inbound);
                    } else {
                        // All account actors are gone; wait briefly before shutdown.
                        tokio::time::sleep(Duration::from_millis(100)).await;
                        break;
                    }
                }
            }
        }
    }
}

struct MdConnectionOutcome {
    established: bool,
    error: Option<String>,
}

struct MdSession<'a> {
    config: &'a IpcRuntimeConfig,
    accounts: &'a Arc<RwLock<BTreeMap<String, ActorHandle>>>,
    writer: IpcWriter,
    subscriptions: &'a mut MarketSubscriptions,
    sent: DesiredSubscriptions,
    phase: SessionPhase,
    sync_initiated: bool,
    tracker: &'a mut StreamTracker,
    state: &'a MdRuntimeState,
    last_rx: Instant,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum SessionPhase {
    Handshaking,
    Resuming,
    Ready,
}

async fn run_md_connection(
    config: &IpcRuntimeConfig,
    accounts: &Arc<RwLock<BTreeMap<String, ActorHandle>>>,
    outbound: &mut mpsc::UnboundedReceiver<MarketInbound>,
    subscriptions: &mut MarketSubscriptions,
    tracker: &mut StreamTracker,
    state: &MdRuntimeState,
) -> MdConnectionOutcome {
    let options = ConnectOptions {
        transport: config.transport.clone(),
        encoding: config.encoding,
        tls: config.tls.clone(),
    };
    let mut connection = match IpcConnection::connect(&options).await {
        Ok(connection) => connection,
        Err(error) => {
            return MdConnectionOutcome {
                established: false,
                error: Some(format!("connect failed: {error}")),
            };
        }
    };
    tracing::info!("shared market IPC transport connected");
    state.update(|status| {
        status.connected = false;
        status.ready = false;
        status.error.clear();
    });
    broadcast_status(accounts, StatusUpdate::MdConnecting).await;

    let hello = HelloBody {
        version: PROTOCOL_VERSION,
        role: ROLE_NODE.to_string(),
        name: config.name.clone(),
        gateway_id: config.gateway_id.clone(),
        controller_id: config.controller_id.clone(),
        md_present: Some(true),
        td_present: Some(false),
    };
    if let Err(error) = connection.send(FrameType::Hello, &hello).await {
        return MdConnectionOutcome {
            established: false,
            error: Some(format!("send hello: {error}")),
        };
    }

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
                    tracing::debug!(%error, "shared market IPC reader stopped");
                    break;
                }
            }
        }
    });

    let mut session = MdSession {
        config,
        accounts,
        writer,
        sent: DesiredSubscriptions::default(),
        phase: SessionPhase::Handshaking,
        sync_initiated: false,
        subscriptions,
        tracker,
        state,
        last_rx: Instant::now(),
    };
    let result = md_session_loop(&mut session, &mut frame_rx, outbound).await;
    let established = session.phase == SessionPhase::Ready;
    reader_task.abort();
    let _ = reader_task.await;
    MdConnectionOutcome {
        established,
        error: result.err(),
    }
}

async fn md_session_loop(
    session: &mut MdSession<'_>,
    frame_rx: &mut mpsc::Receiver<Frame>,
    outbound: &mut mpsc::UnboundedReceiver<MarketInbound>,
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
                    return Err("shared market IPC reader closed".to_string());
                };
                session.last_rx = Instant::now();
                if session.handle_frame(&frame).await? {
                    return Ok(());
                }
            }
            inbound = outbound.recv() => {
                let Some(inbound) = inbound else {
                    return Ok(());
                };
                session.subscriptions.apply(inbound);
                session.flush_subscriptions().await?;
            }
            _ = heartbeat.tick() => {
                if session.phase != SessionPhase::Handshaking {
                    session
                        .writer
                        .send(FrameType::Heartbeat, &HeartbeatBody {})
                        .await
                        .map_err(|error| format!("send heartbeat: {error}"))?;
                }
                if session.last_rx.elapsed() > session.config.heartbeat_timeout {
                    return Err("shared market IPC heartbeat timeout".to_string());
                }
            }
            _ = tokio::time::sleep_until(handshake_deadline), if session.phase == SessionPhase::Handshaking => {
                return Err("shared market IPC handshake timeout".to_string());
            }
            _ = tokio::time::sleep_until(heartbeat_deadline) => {
                return Err("shared market IPC heartbeat timeout".to_string());
            }
        }
    }
}

impl MdSession<'_> {
    async fn begin_sync(&mut self) -> Result<(), String> {
        self.sync_initiated = true;
        self.sent = self.subscriptions.desired.clone();
        let body = self.sent.body();
        if !self.sent.is_empty() {
            self.writer
                .send(FrameType::Subscribe, &body)
                .await
                .map_err(|error| format!("send initial subscribe: {error}"))?;
        }
        let resume = ResumeBody {
            epoch: self.tracker.epoch.clone(),
            md_next_seq: self.tracker.next_seq(),
            td_next_seq: 1,
        };
        self.writer
            .send(FrameType::Resume, &resume)
            .await
            .map_err(|error| format!("send resume: {error}"))?;
        self.phase = SessionPhase::Resuming;
        Ok(())
    }

    async fn flush_subscriptions(&mut self) -> Result<(), String> {
        if self.phase != SessionPhase::Ready {
            return Ok(());
        }
        for patch in self.subscriptions.desired.reconcile(&self.sent) {
            tracing::debug!(
                symbols = patch.symbols.len(),
                klines = patch.klines.len(),
                release = patch.release,
                "shared MD subscription delta"
            );
            self.writer
                .send(FrameType::Subscribe, &patch)
                .await
                .map_err(|error| format!("send subscribe: {error}"))?;
            self.sent.apply(patch);
        }
        Ok(())
    }

    async fn handle_frame(&mut self, frame: &Frame) -> Result<bool, String> {
        match frame.frame_type {
            FrameType::Hello => {
                let hello: HelloBody =
                    decode_body(frame).map_err(|error| format!("decode hello: {error}"))?;
                let identity_ok = self.config.gateway_id.is_empty()
                    || hello.gateway_id.is_empty()
                    || hello.gateway_id == self.config.gateway_id;
                let capability_ok = hello.md_present != Some(false);
                let ok = hello.version == PROTOCOL_VERSION
                    && hello.role == ROLE_GATEWAY
                    && identity_ok
                    && capability_ok;
                self.writer
                    .send(
                        FrameType::HelloAck,
                        &HelloAckBody {
                            ok,
                            error: if ok {
                                String::new()
                            } else if !capability_ok {
                                "gateway has no market-data adapter".to_string()
                            } else if !identity_ok {
                                format!(
                                    "gateway identity mismatch: expected '{}', got '{}'",
                                    self.config.gateway_id, hello.gateway_id
                                )
                            } else {
                                "role/version mismatch".to_string()
                            },
                            gateway_id: hello.gateway_id.clone(),
                            controller_id: self.config.controller_id.clone(),
                            md_present: Some(true),
                            td_present: Some(false),
                        },
                    )
                    .await
                    .map_err(|error| format!("send hello ack: {error}"))?;
                if !ok {
                    return Err("shared market gateway hello rejected".to_string());
                }
                if !self.sync_initiated {
                    tracing::info!(
                        peer = %hello.name,
                        gateway_id = %hello.gateway_id,
                        "shared market IPC hello accepted"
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
                if ack.md_present == Some(false) {
                    return Err("gateway has no market-data adapter".to_string());
                }
                if !self.sync_initiated {
                    self.begin_sync().await?;
                }
            }
            FrameType::ResumeAck => {
                let ack: ResumeAckBody =
                    decode_body(frame).map_err(|error| format!("decode resume ack: {error}"))?;
                self.phase = SessionPhase::Ready;
                self.state.update(|status| {
                    status.connected = true;
                    status.ready = true;
                    status.seq = ack.md_from_seq;
                    if !ack.epoch.is_empty() {
                        status.epoch = ack.epoch.clone();
                    }
                    status.error = ack.error.clone();
                });
                broadcast_status(
                    self.accounts,
                    StatusUpdate::MdResumeAck {
                        epoch: ack.epoch.clone(),
                        md_from_seq: ack.md_from_seq,
                        error: ack.error.clone(),
                    },
                )
                .await;
                if ack.md_reset_required {
                    let body = self.sent.body();
                    if !body.symbols.is_empty() || !body.klines.is_empty() {
                        let mut release = body.clone();
                        release.release = true;
                        self.writer
                            .send(FrameType::Subscribe, &release)
                            .await
                            .map_err(|error| format!("send md release: {error}"))?;
                        self.writer
                            .send(FrameType::Subscribe, &body)
                            .await
                            .map_err(|error| format!("send md resubscribe: {error}"))?;
                    }
                }
                self.flush_subscriptions().await?;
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
                    .map_err(|error| format!("decode market push: {error}"))?;
                let meta = stream_meta(&value);
                let before = (
                    self.tracker.duplicates,
                    self.tracker.gaps,
                    self.tracker.epoch_changes,
                );
                let accepted = self.tracker.observe(&meta);
                let after = (
                    self.tracker.duplicates,
                    self.tracker.gaps,
                    self.tracker.epoch_changes,
                );
                if before != after {
                    broadcast_status(
                        self.accounts,
                        StatusUpdate::MdStats {
                            duplicates: self.tracker.duplicates,
                            gaps: self.tracker.gaps,
                            epoch_changes: self.tracker.epoch_changes,
                        },
                    )
                    .await;
                }
                if !accepted {
                    return Ok(false);
                }
                self.state.update(|status| {
                    status.connected = true;
                    status.ready = true;
                    status.seq = meta.seq;
                    status.error.clear();
                });
                let patch = MarketDataPatch::from_value(&value["data"]);
                for actor in accounts_snapshot(self.accounts) {
                    actor
                        .apply_market(patch.clone())
                        .await
                        .map_err(|_| "node actor unavailable".to_string())?;
                    let _ = actor
                        .status(StatusUpdate::MarketFrame { seq: meta.seq })
                        .await;
                }
            }
            FrameType::SubscribeAck => {
                let ack: SubscribeAckBody =
                    decode_body(frame).map_err(|error| format!("decode subscribe ack: {error}"))?;
                if !ack.ok {
                    tracing::warn!(error = %ack.error, "shared market subscribe rejected");
                }
            }
            FrameType::GatewayEvent => {
                let event: GatewayEventBody =
                    decode_body(frame).map_err(|error| format!("decode gateway event: {error}"))?;
                tracing::warn!(kind = ?event.kind, text = %event.text, "shared market gateway event");
                if matches!(event.kind, GatewayEventKind::Disconnected) {
                    return Err(event.text);
                }
            }
            FrameType::Goodbye => return Ok(true),
            FrameType::TradePush
            | FrameType::TradeSnapshot
            | FrameType::CommandAck
            | FrameType::ServiceResponse => {
                tracing::debug!(frame = ?frame.frame_type, "ignoring trade frame on shared MD link");
            }
            other => tracing::debug!(?other, "ignoring frame on shared MD link"),
        }
        Ok(false)
    }
}

// ---------------------------------------------------------------------------
// TD-only runtime
// ---------------------------------------------------------------------------

pub async fn run_td_ipc(
    config: IpcRuntimeConfig,
    actor: ActorHandle,
    mut outbound: mpsc::UnboundedReceiver<IpcOutbound>,
) {
    let mut td_tracker = StreamTracker::default();
    let mut backoff = INITIAL_BACKOFF;
    tracing::info!(
        name = %config.name,
        gateway_id = %config.gateway_id,
        transport = ?config.transport,
        "TD IPC runtime starting"
    );
    loop {
        while let Ok(item) = outbound.try_recv() {
            match item {
                IpcOutbound::Subscribe(_) => {
                    tracing::debug!("ignoring subscribe on TD-only IPC link");
                }
                IpcOutbound::Command { reply, .. } => {
                    let _ = reply.send(Err(IpcError::Closed("ipc disconnected".to_string())));
                }
                IpcOutbound::Service { reply, .. } => {
                    let _ = reply.send(Err(IpcError::Closed("ipc disconnected".to_string())));
                }
            }
        }
        let outcome = run_td_connection(&config, &actor, &mut outbound, &mut td_tracker).await;
        let reason = outcome
            .error
            .clone()
            .unwrap_or_else(|| "td ipc disconnected".to_string());
        if outcome.error.is_some() {
            tracing::warn!(%reason, "TD IPC connection ended");
        } else {
            tracing::info!("TD IPC connection closed");
        }
        actor
            .status(StatusUpdate::TdDisconnected { error: reason })
            .await
            .ok();
        if outcome.established {
            backoff = INITIAL_BACKOFF;
        } else {
            backoff = (backoff * 2).min(MAX_BACKOFF);
        }
        tokio::time::sleep(backoff).await;
    }
}

struct TdConnectionOutcome {
    established: bool,
    error: Option<String>,
}

struct TdSession<'a> {
    config: &'a IpcRuntimeConfig,
    actor: &'a ActorHandle,
    writer: IpcWriter,
    phase: SessionPhase,
    sync_initiated: bool,
    pending: &'a mut PendingReplies,
    tracker: &'a mut StreamTracker,
    last_rx: Instant,
}

async fn run_td_connection(
    config: &IpcRuntimeConfig,
    actor: &ActorHandle,
    outbound: &mut mpsc::UnboundedReceiver<IpcOutbound>,
    tracker: &mut StreamTracker,
) -> TdConnectionOutcome {
    let options = ConnectOptions {
        transport: config.transport.clone(),
        encoding: config.encoding,
        tls: config.tls.clone(),
    };
    let mut connection = match IpcConnection::connect(&options).await {
        Ok(connection) => connection,
        Err(error) => {
            return TdConnectionOutcome {
                established: false,
                error: Some(format!("connect failed: {error}")),
            };
        }
    };
    tracing::info!("TD IPC transport connected");
    actor.status(StatusUpdate::TdConnecting).await.ok();
    let hello = HelloBody {
        version: PROTOCOL_VERSION,
        role: ROLE_NODE.to_string(),
        name: config.name.clone(),
        gateway_id: config.gateway_id.clone(),
        controller_id: config.controller_id.clone(),
        md_present: Some(false),
        td_present: Some(true),
    };
    if let Err(error) = connection.send(FrameType::Hello, &hello).await {
        return TdConnectionOutcome {
            established: false,
            error: Some(format!("send hello: {error}")),
        };
    }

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
                    tracing::debug!(%error, "TD IPC reader stopped");
                    break;
                }
            }
        }
    });

    let mut pending = PendingReplies::default();
    let mut session = TdSession {
        config,
        actor,
        writer,
        phase: SessionPhase::Handshaking,
        sync_initiated: false,
        pending: &mut pending,
        tracker,
        last_rx: Instant::now(),
    };
    let result = td_session_loop(&mut session, &mut frame_rx, outbound).await;
    let established = session.phase == SessionPhase::Ready;
    reader_task.abort();
    let _ = reader_task.await;
    pending.fail_all(
        result
            .as_ref()
            .err()
            .map(String::as_str)
            .unwrap_or("td ipc disconnected"),
    );
    TdConnectionOutcome {
        established,
        error: result.err(),
    }
}

async fn td_session_loop(
    session: &mut TdSession<'_>,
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
                    return Err("td ipc reader closed".to_string());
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
                    session
                        .writer
                        .send(FrameType::Heartbeat, &HeartbeatBody {})
                        .await
                        .map_err(|error| format!("send heartbeat: {error}"))?;
                }
                if session.last_rx.elapsed() > session.config.heartbeat_timeout {
                    return Err("td ipc heartbeat timeout".to_string());
                }
            }
            _ = tokio::time::sleep_until(handshake_deadline), if session.phase == SessionPhase::Handshaking => {
                return Err("td ipc handshake timeout".to_string());
            }
            _ = tokio::time::sleep_until(heartbeat_deadline) => {
                return Err("td ipc heartbeat timeout".to_string());
            }
        }
    }
}

impl TdSession<'_> {
    async fn begin_sync(&mut self) -> Result<(), String> {
        self.sync_initiated = true;
        let resume = ResumeBody {
            epoch: self.tracker.epoch.clone(),
            md_next_seq: 0,
            td_next_seq: self.tracker.next_seq().max(1),
        };
        self.writer
            .send(FrameType::Resume, &resume)
            .await
            .map_err(|error| format!("send resume: {error}"))?;
        self.phase = SessionPhase::Resuming;
        Ok(())
    }

    async fn handle_frame(&mut self, frame: &Frame) -> Result<bool, String> {
        match frame.frame_type {
            FrameType::Hello => {
                let hello: HelloBody =
                    decode_body(frame).map_err(|error| format!("decode hello: {error}"))?;
                let identity_ok = self.config.gateway_id.is_empty()
                    || hello.gateway_id.is_empty()
                    || hello.gateway_id == self.config.gateway_id;
                let capability_ok = hello.td_present != Some(false);
                let ok = hello.version == PROTOCOL_VERSION
                    && hello.role == ROLE_GATEWAY
                    && identity_ok
                    && capability_ok;
                self.writer
                    .send(
                        FrameType::HelloAck,
                        &HelloAckBody {
                            ok,
                            error: if ok {
                                String::new()
                            } else if !capability_ok {
                                "gateway has no trading adapter".to_string()
                            } else if !identity_ok {
                                format!(
                                    "gateway identity mismatch: expected '{}', got '{}'",
                                    self.config.gateway_id, hello.gateway_id
                                )
                            } else {
                                "role/version mismatch".to_string()
                            },
                            gateway_id: hello.gateway_id.clone(),
                            controller_id: self.config.controller_id.clone(),
                            md_present: Some(false),
                            td_present: Some(true),
                        },
                    )
                    .await
                    .map_err(|error| format!("send hello ack: {error}"))?;
                if !ok {
                    return Err("trading gateway hello rejected".to_string());
                }
                if !self.sync_initiated {
                    tracing::info!(
                        peer = %hello.name,
                        gateway_id = %hello.gateway_id,
                        "TD IPC hello accepted"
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
                if ack.td_present == Some(false) {
                    return Err("gateway has no trading adapter".to_string());
                }
                if !self.sync_initiated {
                    self.begin_sync().await?;
                }
            }
            FrameType::ResumeAck => {
                let ack: ResumeAckBody =
                    decode_body(frame).map_err(|error| format!("decode resume ack: {error}"))?;
                self.phase = SessionPhase::Ready;
                self.actor
                    .status(StatusUpdate::TdResumeAck {
                        epoch: ack.epoch,
                        td_from_seq: ack.td_from_seq,
                        td_snapshot_required: ack.td_snapshot_required,
                        error: ack.error,
                    })
                    .await
                    .ok();
            }
            FrameType::Heartbeat => {
                self.writer
                    .send(FrameType::HeartbeatAck, &HeartbeatBody {})
                    .await
                    .map_err(|error| format!("send heartbeat ack: {error}"))?;
            }
            FrameType::HeartbeatAck => {}
            FrameType::TradePush => {
                let value = frame
                    .decode_json()
                    .map_err(|error| format!("decode trade push: {error}"))?;
                let meta = stream_meta(&value);
                let before = (
                    self.tracker.duplicates,
                    self.tracker.gaps,
                    self.tracker.epoch_changes,
                );
                let accepted = self.tracker.observe(&meta);
                let after = (
                    self.tracker.duplicates,
                    self.tracker.gaps,
                    self.tracker.epoch_changes,
                );
                if before != after {
                    report_td_stats(
                        self.actor,
                        self.tracker.duplicates,
                        self.tracker.gaps,
                        self.tracker.epoch_changes,
                    )
                    .await;
                }
                if !accepted {
                    return Ok(false);
                }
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
                let before = (
                    self.tracker.duplicates,
                    self.tracker.gaps,
                    self.tracker.epoch_changes,
                );
                let accepted = self.tracker.observe(&meta);
                let after = (
                    self.tracker.duplicates,
                    self.tracker.gaps,
                    self.tracker.epoch_changes,
                );
                if before != after {
                    report_td_stats(
                        self.actor,
                        self.tracker.duplicates,
                        self.tracker.gaps,
                        self.tracker.epoch_changes,
                    )
                    .await;
                }
                if !accepted {
                    return Ok(false);
                }
                let ready = value.get("ready").and_then(Value::as_bool).unwrap_or(true);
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
                    tracing::warn!(kind = ?event.kind, text = %event.text, "TD gateway event");
                    self.actor
                        .status(StatusUpdate::TdDisconnected { error: event.text })
                        .await
                        .ok();
                }
            }
            FrameType::SubscribeAck => {
                let ack: SubscribeAckBody =
                    decode_body(frame).map_err(|error| format!("decode subscribe ack: {error}"))?;
                if !ack.ok {
                    tracing::warn!(error = %ack.error, "unexpected subscribe ack on TD link");
                }
            }
            FrameType::CommandAck => {
                let ack: CommandAckBody =
                    decode_body(frame).map_err(|error| format!("decode command ack: {error}"))?;
                if let Some(reply) = self.pending.commands.remove(&ack.order_id) {
                    let _ = reply.send(Ok(ack));
                } else {
                    tracing::warn!(order_id = %ack.order_id, "unmatched TD command ack");
                }
            }
            FrameType::ServiceResponse => {
                let response: ServiceResponse = decode_body(frame)
                    .map_err(|error| format!("decode service response: {error}"))?;
                if let Some(reply) = self.pending.services.remove(&response.rid) {
                    let _ = reply.send(Ok(response));
                } else {
                    tracing::warn!(rid = response.rid, "unmatched TD service response");
                }
            }
            FrameType::Goodbye => return Ok(true),
            FrameType::MarketDataPush => {
                tracing::debug!("ignoring market data frame on TD-only link");
            }
            other => tracing::debug!(?other, "ignoring frame on TD link"),
        }
        Ok(false)
    }

    async fn handle_outbound(&mut self, item: IpcOutbound) -> Result<(), String> {
        match item {
            IpcOutbound::Subscribe(_) => {
                tracing::debug!("ignoring subscription on TD-only link");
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

async fn report_td_stats(actor: &ActorHandle, duplicates: u64, gaps: u64, epoch_changes: u64) {
    actor
        .status(StatusUpdate::TdStats {
            duplicates,
            gaps,
            epoch_changes,
        })
        .await
        .ok();
}

fn ctp_expected_disconnect_now() -> bool {
    const CST_OFFSET_SECS: i64 = 8 * 3600;
    let secs = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|duration| duration.as_secs() as i64)
        .unwrap_or(0)
        + CST_OFFSET_SECS;
    let days = secs.div_euclid(86_400);
    let minutes = secs.rem_euclid(86_400) / 60;
    let weekday = (days + 3).rem_euclid(7);
    let in_session = match weekday {
        5 => minutes < 2 * 60 + 30,
        6 => false,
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
