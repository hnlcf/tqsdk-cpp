use std::collections::{BTreeMap, VecDeque};
use std::sync::Arc;
use std::time::{Duration, Instant};

use serde::Serialize;
use serde_json::{Map, Value, json};
use tokio::io::{AsyncRead, AsyncWrite};
use tokio::net::TcpListener;
use tokio::sync::{mpsc, watch};
use tokio::task::JoinSet;
use tokio_rustls::TlsAcceptor;
use tqsdk_ipc::{
    CommandAckBody, CommandBody, Frame, FrameEncoding, FrameType, HeartbeatBody, HelloAckBody,
    HelloBody, PROTOCOL_VERSION, ROLE_GATEWAY, ROLE_NODE, ResumeBody, ServiceRequest,
    ServiceResponse, SubscribeAckBody, SubscribeBody, decode_body, encode_body, read_frame,
    write_body, write_frame,
};

use crate::config::{LoadedGatewayConfig, MdRuntimeConfig, TdRuntimeConfig};
use crate::hub::{HubEvent, HubHandle, ReplayTradeFrame};
use crate::md::{MdHandle, run_mock};
use crate::td::TdHandle;

const COMMAND_CACHE_TTL: Duration = Duration::from_secs(300);
const COMMAND_CACHE_MAX_ENTRIES: usize = 4096;
const OUTBOUND_QUEUE: usize = 1024;
const COMMAND_QUEUE: usize = 512;

#[derive(Debug, Default)]
struct SubscriptionDelta {
    added_symbols: Vec<String>,
    added_klines: Vec<(String, i64, i32)>,
    released_symbols: Vec<String>,
    released_klines: Vec<(String, i64)>,
}

#[derive(Debug, Default)]
struct SessionSubscriptions {
    symbols: BTreeMap<String, usize>,
    klines: BTreeMap<(String, i64), (i32, usize)>,
}

impl SessionSubscriptions {
    fn apply(&mut self, body: &SubscribeBody) -> SubscriptionDelta {
        let mut delta = SubscriptionDelta::default();
        if body.release {
            for symbol in &body.symbols {
                let remove = if let Some(count) = self.symbols.get_mut(symbol) {
                    *count = count.saturating_sub(1);
                    *count == 0
                } else {
                    false
                };
                if remove {
                    self.symbols.remove(symbol);
                    delta.released_symbols.push(symbol.clone());
                }
            }
            for kline in &body.klines {
                let key = (kline.symbol.clone(), kline.duration_ns);
                let remove = if let Some((_, count)) = self.klines.get_mut(&key) {
                    *count = count.saturating_sub(1);
                    *count == 0
                } else {
                    false
                };
                if remove {
                    self.klines.remove(&key);
                    delta.released_klines.push(key);
                }
            }
        } else {
            for symbol in &body.symbols {
                if symbol.is_empty() {
                    continue;
                }
                let count = self.symbols.entry(symbol.clone()).or_insert(0);
                if *count == 0 {
                    delta.added_symbols.push(symbol.clone());
                }
                *count += 1;
            }
            for kline in &body.klines {
                if kline.symbol.is_empty() || kline.duration_ns <= 0 {
                    continue;
                }
                let key = (kline.symbol.clone(), kline.duration_ns);
                let width = kline.view_width.max(200);
                let entry = self.klines.entry(key.clone()).or_insert((width, 0));
                if entry.1 == 0 {
                    delta.added_klines.push((key.0.clone(), key.1, width));
                } else if width > entry.0 {
                    entry.0 = width;
                    delta.added_klines.push((key.0.clone(), key.1, width));
                }
                entry.1 += 1;
            }
        }
        delta
    }

    #[cfg(test)]
    fn has_any(&self) -> bool {
        !self.symbols.is_empty() || !self.klines.is_empty()
    }
}

/// Filter a hub market-data body down to the exact quotes and klines this
/// session is subscribed to, so one node can never receive another node's data.
fn filter_market_body(body: &Value, subscriptions: &SessionSubscriptions) -> Option<Value> {
    let data = body.get("data")?.as_object()?;
    let mut filtered = Map::new();
    if let Some(quotes) = data.get("quotes").and_then(Value::as_object) {
        let mut selected = Map::new();
        for (symbol, fields) in quotes {
            if subscriptions.symbols.contains_key(symbol) {
                selected.insert(symbol.clone(), fields.clone());
            }
        }
        if !selected.is_empty() {
            filtered.insert("quotes".to_string(), Value::Object(selected));
        }
    }
    if let Some(klines) = data.get("klines").and_then(Value::as_object) {
        let mut selected_symbols = Map::new();
        for (symbol, durations) in klines {
            let Some(durations) = durations.as_object() else {
                continue;
            };
            let mut selected_durations = Map::new();
            for (duration, payload) in durations {
                let Ok(duration_ns) = duration.parse::<i64>() else {
                    continue;
                };
                if subscriptions
                    .klines
                    .contains_key(&(symbol.clone(), duration_ns))
                {
                    selected_durations.insert(duration.clone(), payload.clone());
                }
            }
            if !selected_durations.is_empty() {
                selected_symbols.insert(symbol.clone(), Value::Object(selected_durations));
            }
        }
        if !selected_symbols.is_empty() {
            filtered.insert("klines".to_string(), Value::Object(selected_symbols));
        }
    }
    if filtered.is_empty() {
        return None;
    }
    let mut out = body.as_object()?.clone();
    out.insert("data".to_string(), Value::Object(filtered));
    Some(Value::Object(out))
}

struct OutboundFrame {
    frame_type: FrameType,
    payload: Vec<u8>,
}

#[derive(Clone)]
struct FrameSender {
    tx: mpsc::Sender<OutboundFrame>,
    encoding: FrameEncoding,
}

impl FrameSender {
    async fn send_body<T: Serialize>(&self, frame_type: FrameType, body: &T) -> Result<(), String> {
        let payload = encode_body(body, self.encoding)
            .map_err(|error| format!("encode {frame_type:?}: {error}"))?;
        self.tx
            .send(OutboundFrame {
                frame_type,
                payload,
            })
            .await
            .map_err(|_| "gateway writer stopped".to_string())
    }

    async fn send_value(&self, frame_type: FrameType, body: &Value) -> Result<(), String> {
        self.send_body(frame_type, body).await
    }
}

async fn writer_loop<W: AsyncWrite + Unpin>(
    mut writer: W,
    mut rx: mpsc::Receiver<OutboundFrame>,
    encoding: FrameEncoding,
    error_tx: mpsc::Sender<String>,
) {
    while let Some(frame) = rx.recv().await {
        if let Err(error) =
            write_frame(&mut writer, frame.frame_type, encoding, &frame.payload).await
        {
            let _ = error_tx
                .send(format!("write {}: {error}", frame.frame_type_str()))
                .await;
            break;
        }
    }
}

impl OutboundFrame {
    fn frame_type_str(&self) -> String {
        format!("{:?}", self.frame_type)
    }
}

// The trait is intentionally local so this module can be used with TCP/UDS and
// future TLS streams without changing session logic.
trait GatewayStream: AsyncRead + AsyncWrite + Unpin + Send {}
impl<T: AsyncRead + AsyncWrite + Unpin + Send> GatewayStream for T {}

fn md_kind(config: &MdRuntimeConfig) -> &'static str {
    match config {
        MdRuntimeConfig::None => "none",
        MdRuntimeConfig::Mock(_) => "mock",
        MdRuntimeConfig::Tq(_) => "tq",
        MdRuntimeConfig::Ctp(_) => "ctp",
    }
}

fn td_kind(config: &TdRuntimeConfig) -> &'static str {
    match config {
        TdRuntimeConfig::None => "none",
        TdRuntimeConfig::Sim(_) => "sim",
        TdRuntimeConfig::Tq(_) => "tq",
        TdRuntimeConfig::Ctp(_) => "ctp",
    }
}

pub async fn run(config: LoadedGatewayConfig) -> Result<(), String> {
    let config = Arc::new(config);
    let hub = HubHandle::spawn();
    let td = match &config.td {
        TdRuntimeConfig::None => None,
        TdRuntimeConfig::Sim(sim) => Some(TdHandle::sim(sim.clone(), hub.clone())),
        TdRuntimeConfig::Tq(tq) => Some(TdHandle::tq(tq.clone(), hub.clone())),
        TdRuntimeConfig::Ctp(ctp) => Some(TdHandle::ctp(ctp.clone(), hub.clone())),
    };
    let md_present = !matches!(config.md, MdRuntimeConfig::None);
    tracing::info!(
        md = md_kind(&config.md),
        td = td_kind(&config.td),
        transport = ?config.ipc.transport,
        encoding = ?config.ipc.encoding,
        tls = config.ipc.tls.is_some(),
        "gateway adapters configured"
    );
    let md = match &config.md {
        MdRuntimeConfig::None => None,
        MdRuntimeConfig::Mock(mock) => {
            let mock = mock.clone();
            let hub = hub.clone();
            let td = td.clone();
            tokio::spawn(async move { run_mock(mock, hub, td).await });
            None
        }
        MdRuntimeConfig::Tq(tq) => Some(MdHandle::spawn_tq(tq.clone(), hub.clone())),
        MdRuntimeConfig::Ctp(ctp) => Some(MdHandle::ctp(ctp.clone(), hub.clone())),
    };
    let td_lease = if td.is_some() {
        Some(Arc::new(std::sync::Mutex::new(None::<String>)))
    } else {
        None
    };
    let (shutdown_tx, shutdown_rx) = watch::channel(false);
    let shutdown_future = shutdown_signal();
    tokio::pin!(shutdown_future);

    let result = match config.ipc.transport.clone() {
        tqsdk_ipc::Transport::Tcp { host, port } => {
            let acceptor = config
                .ipc
                .tls
                .as_ref()
                .map(|tls| {
                    tls.server_config()
                        .map(|config| TlsAcceptor::from(std::sync::Arc::new(config)))
                })
                .transpose()
                .map_err(|error| format!("IPC TLS server config: {error}"))?;
            let listener = TcpListener::bind((host.as_str(), port))
                .await
                .map_err(|error| format!("bind tcp {host}:{port}: {error}"))?;
            let local = listener.local_addr().map_err(|error| error.to_string())?;
            tracing::info!(%local, tls = acceptor.is_some(), "gateway IPC TCP listening");
            let mut sessions: JoinSet<()> = JoinSet::new();
            let mut result = Ok(());
            loop {
                tokio::select! {
                    _ = &mut shutdown_future => {
                        tracing::info!("gateway shutdown signal received");
                        break;
                    }
                    Some(joined) = sessions.join_next(), if !sessions.is_empty() => {
                        if let Err(error) = joined {
                            tracing::debug!(%error, "gateway session task failed");
                        }
                    }
                    accepted = listener.accept() => {
                        let (stream, peer) = match accepted {
                            Ok(accepted) => accepted,
                            Err(error) => {
                                result = Err(format!("accept: {error}"));
                                break;
                            }
                        };
                        let config = config.clone();
                        let hub = hub.clone();
                        let td = td.clone();
                        let md = md.clone();
                        let acceptor = acceptor.clone();
                        let td_lease = td_lease.clone();
                        let mut shutdown = shutdown_rx.clone();
                        sessions.spawn(async move {
                            tracing::debug!(%peer, "IPC TCP connection accepted");
                            let result = match acceptor {
                                Some(acceptor) => match acceptor.accept(stream).await {
                                    Ok(stream) => {
                                        serve_session(
                                            stream,
                                            config,
                                            hub,
                                            td,
                                            md,
                                            md_present,
                                            td_lease,
                                            &mut shutdown,
                                        )
                                        .await
                                    }
                                    Err(error) => Err(format!("IPC TLS accept: {error}")),
                                },
                                None => {
                                    serve_session(
                                        stream,
                                        config,
                                        hub,
                                        td,
                                        md,
                                        md_present,
                                        td_lease,
                                        &mut shutdown,
                                    )
                                    .await
                                }
                            };
                            if let Err(error) = result {
                                tracing::warn!(%error, "gateway session ended");
                            }
                        });
                    }
                }
            }
            drop(listener);
            shutdown_tx.send(true).ok();
            let drain = async { while sessions.join_next().await.is_some() {} };
            if tokio::time::timeout(Duration::from_secs(5), drain)
                .await
                .is_err()
            {
                sessions.abort_all();
            }
            result
        }
        tqsdk_ipc::Transport::Uds { socket } => {
            if let Some(parent) = socket.parent()
                && !parent.as_os_str().is_empty()
            {
                std::fs::create_dir_all(parent)
                    .map_err(|error| format!("create uds dir {}: {error}", parent.display()))?;
            }
            let _ = std::fs::remove_file(&socket);
            let listener = tokio::net::UnixListener::bind(&socket)
                .map_err(|error| format!("bind uds {}: {error}", socket.display()))?;
            tracing::info!(socket = %socket.display(), "rust gateway listening");
            let mut sessions: JoinSet<()> = JoinSet::new();
            let mut result = Ok(());
            loop {
                tokio::select! {
                    _ = &mut shutdown_future => {
                        tracing::info!("gateway shutdown signal received");
                        break;
                    }
                    Some(joined) = sessions.join_next(), if !sessions.is_empty() => {
                        if let Err(error) = joined {
                            tracing::debug!(%error, "gateway session task failed");
                        }
                    }
                    accepted = listener.accept() => {
                        let (stream, _peer) = match accepted {
                            Ok(accepted) => accepted,
                            Err(error) => {
                                result = Err(format!("accept: {error}"));
                                break;
                            }
                        };
                        let config = config.clone();
                        let hub = hub.clone();
                        let td = td.clone();
                        let md = md.clone();
                        let td_lease = td_lease.clone();
                        let mut shutdown = shutdown_rx.clone();
                        sessions.spawn(async move {
                            if let Err(error) = serve_session(
                                stream,
                                config,
                                hub,
                                td,
                                md,
                                md_present,
                                td_lease,
                                &mut shutdown,
                            )
                            .await
                            {
                                tracing::warn!(%error, "gateway session ended");
                            }
                        });
                    }
                }
            }
            drop(listener);
            let _ = std::fs::remove_file(&socket);
            shutdown_tx.send(true).ok();
            let drain = async { while sessions.join_next().await.is_some() {} };
            if tokio::time::timeout(Duration::from_secs(5), drain)
                .await
                .is_err()
            {
                sessions.abort_all();
            }
            result
        }
    };
    if let Some(md) = &md {
        md.shutdown().await;
    }
    if let Some(td) = &td {
        td.shutdown().await;
    }
    tracing::info!("gateway stopped");
    result
}

async fn shutdown_signal() {
    #[cfg(unix)]
    {
        use tokio::signal::unix::{SignalKind, signal};
        if let Ok(mut terminate) = signal(SignalKind::terminate()) {
            tokio::select! {
                _ = tokio::signal::ctrl_c() => {}
                _ = terminate.recv() => {}
            }
            return;
        }
    }
    let _ = tokio::signal::ctrl_c().await;
}

#[derive(Clone)]
struct TdLeaseGuard {
    lease: Arc<std::sync::Mutex<Option<String>>>,
    owner: String,
}

impl Drop for TdLeaseGuard {
    fn drop(&mut self) {
        let mut guard = self.lease.lock().unwrap_or_else(|error| error.into_inner());
        if guard.as_deref() == Some(self.owner.as_str()) {
            *guard = None;
        }
    }
}

#[allow(clippy::too_many_arguments)]
async fn serve_session<S: GatewayStream + 'static>(
    mut stream: S,
    config: Arc<LoadedGatewayConfig>,
    hub: HubHandle,
    td: Option<TdHandle>,
    md: Option<MdHandle>,
    md_present: bool,
    td_lease: Option<Arc<std::sync::Mutex<Option<String>>>>,
    shutdown: &mut watch::Receiver<bool>,
) -> Result<(), String> {
    if *shutdown.borrow() {
        return Ok(());
    }
    let hello = HelloBody {
        version: PROTOCOL_VERSION,
        role: ROLE_GATEWAY.to_string(),
        name: config.ipc.name.clone(),
        gateway_id: config.gateway_id.clone(),
        controller_id: config.required_controller_id.clone(),
        md_present: Some(md_present),
        td_present: Some(td.is_some()),
    };
    send_direct(&mut stream, config.ipc.encoding, FrameType::Hello, &hello).await?;

    let handshake_deadline = tokio::time::Instant::now() + config.ipc.handshake_timeout;
    let mut handshake = false;
    let mut lease_guard: Option<TdLeaseGuard> = None;
    while !handshake {
        let frame = tokio::select! {
            biased;
            _ = shutdown.changed() => return Ok(()),
            result = tokio::time::timeout_at(handshake_deadline, read_frame(&mut stream)) => {
                result
                    .map_err(|_| "handshake timeout".to_string())?
                    .map_err(|error| format!("handshake read: {error}"))?
            }
        };
        match frame.frame_type {
            FrameType::Hello => {
                let hello: HelloBody = decode_body(&frame).map_err(|error| error.to_string())?;
                let mut reject: Option<String> = None;
                if hello.version != PROTOCOL_VERSION || hello.role != ROLE_NODE {
                    reject = Some("role/version mismatch".to_string());
                } else if !config.required_controller_id.is_empty()
                    && hello.controller_id != config.required_controller_id
                {
                    reject = Some(format!(
                        "controller identity mismatch: expected '{}'",
                        config.required_controller_id
                    ));
                } else if hello.md_present == Some(true) && !md_present {
                    reject = Some("node requested market data on a TD-only gateway".to_string());
                } else if hello.td_present == Some(true) && td.is_none() {
                    reject = Some("node requested trading on an MD-only gateway".to_string());
                }
                if reject.is_none()
                    && td.is_some()
                    && let Some(lease) = &td_lease
                {
                    let owner = if hello.controller_id.is_empty() {
                        hello.name.clone()
                    } else {
                        hello.controller_id.clone()
                    };
                    let maybe_reject = {
                        let mut guard = lease.lock().unwrap_or_else(|e| e.into_inner());
                        if let Some(existing) = guard.as_deref()
                            && !existing.is_empty()
                            && existing != owner
                        {
                            Some(format!("trading gateway is leased to '{existing}'"))
                        } else {
                            *guard = Some(owner.clone());
                            None
                        }
                    };
                    if let Some(reason) = maybe_reject {
                        reject = Some(reason);
                    } else {
                        lease_guard = Some(TdLeaseGuard {
                            lease: lease.clone(),
                            owner,
                        });
                    }
                }
                if let Some(error) = reject {
                    send_direct(
                        &mut stream,
                        config.ipc.encoding,
                        FrameType::HelloAck,
                        &HelloAckBody {
                            ok: false,
                            error: error.clone(),
                            gateway_id: config.gateway_id.clone(),
                            controller_id: config.required_controller_id.clone(),
                            md_present: Some(md_present),
                            td_present: Some(td.is_some()),
                        },
                    )
                    .await?;
                    return Err(format!("node hello rejected: {error}"));
                }
                send_direct(
                    &mut stream,
                    config.ipc.encoding,
                    FrameType::HelloAck,
                    &HelloAckBody {
                        ok: true,
                        error: String::new(),
                        gateway_id: config.gateway_id.clone(),
                        controller_id: config.required_controller_id.clone(),
                        md_present: Some(md_present),
                        td_present: Some(td.is_some()),
                    },
                )
                .await?;
                tracing::info!(
                    peer = %hello.name,
                    controller_id = %hello.controller_id,
                    version = hello.version,
                    encoding = ?config.ipc.encoding,
                    "node handshake ok"
                );
                handshake = true;
            }
            FrameType::HelloAck => {
                let ack: HelloAckBody = decode_body(&frame).map_err(|error| error.to_string())?;
                if !ack.ok {
                    return Err(format!("gateway hello rejected: {}", ack.error));
                }
                handshake = true;
            }
            other => return Err(format!("unexpected handshake frame {other:?}")),
        }
    }

    let (mut reader, write_half) = tokio::io::split(stream);
    let (frame_tx, mut frame_rx) = mpsc::channel(16);
    let reader_task = tokio::spawn(async move {
        loop {
            match read_frame(&mut reader).await {
                Ok(frame) => {
                    if frame_tx.send(frame).await.is_err() {
                        break;
                    }
                }
                Err(error) => {
                    tracing::debug!(%error, "gateway IPC reader stopped");
                    break;
                }
            }
        }
    });

    let (outbound_tx, outbound_rx) = mpsc::channel(OUTBOUND_QUEUE);
    let sender = FrameSender {
        tx: outbound_tx,
        encoding: config.ipc.encoding,
    };
    let (writer_error_tx, mut writer_error_rx) = mpsc::channel(1);
    let writer_task = tokio::spawn(writer_loop(
        write_half,
        outbound_rx,
        config.ipc.encoding,
        writer_error_tx,
    ));
    let (command_tx, command_rx) = mpsc::channel::<CommandBody>(COMMAND_QUEUE);
    let command_task = tokio::spawn(command_worker(command_rx, td.clone(), sender.clone()));

    let mut session = Session {
        config: &config,
        hub: &hub,
        td: &td,
        md: &md,
        md_present,
        sender,
        subscriptions: SessionSubscriptions::default(),
        command_tx,
        events: hub.subscribe(),
        service_tasks: JoinSet::new(),
    };
    let result = session_loop(&mut session, &mut frame_rx, &mut writer_error_rx, shutdown).await;
    drop(lease_guard);

    reader_task.abort();
    command_task.abort();
    session.service_tasks.abort_all();
    writer_task.abort();
    let _ = reader_task.await;
    let _ = command_task.await;
    let _ = writer_task.await;
    result
}

struct Session<'a> {
    config: &'a LoadedGatewayConfig,
    hub: &'a HubHandle,
    td: &'a Option<TdHandle>,
    md: &'a Option<MdHandle>,
    md_present: bool,
    sender: FrameSender,
    subscriptions: SessionSubscriptions,
    command_tx: mpsc::Sender<CommandBody>,
    events: tokio::sync::broadcast::Receiver<Arc<HubEvent>>,
    service_tasks: JoinSet<()>,
}

async fn session_loop(
    session: &mut Session<'_>,
    frame_rx: &mut mpsc::Receiver<Frame>,
    writer_error_rx: &mut mpsc::Receiver<String>,
    shutdown: &mut watch::Receiver<bool>,
) -> Result<(), String> {
    let mut heartbeat = tokio::time::interval(session.config.ipc.heartbeat_interval);
    heartbeat.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
    let mut last_rx = Instant::now();
    loop {
        tokio::select! {
            biased;
            _ = shutdown.changed() => {
                break;
            }
            frame = frame_rx.recv() => {
                let Some(frame) = frame else {
                    return Err("IPC reader closed".to_string());
                };
                last_rx = Instant::now();
                if session.handle_frame(frame).await? {
                    break;
                }
            }
            event = session.events.recv() => {
                match event {
                    Ok(event) => session.forward_event(event).await?,
                    Err(tokio::sync::broadcast::error::RecvError::Lagged(skipped)) => {
                        return Err(format!("hub broadcast lagged by {skipped}; resyncing session"));
                    }
                    Err(tokio::sync::broadcast::error::RecvError::Closed) => {
                        return Err("hub event stream closed".to_string());
                    }
                }
            }
            error = writer_error_rx.recv() => {
                return Err(error.unwrap_or_else(|| "gateway writer stopped".to_string()));
            }
            _ = heartbeat.tick() => {
                if last_rx.elapsed() > session.config.ipc.heartbeat_timeout {
                    return Err("heartbeat timeout".to_string());
                }
                session.sender
                    .send_body(FrameType::Heartbeat, &HeartbeatBody {})
                    .await?;
            }
            _ = tokio::time::sleep_until(tokio::time::Instant::from_std(last_rx + session.config.ipc.heartbeat_timeout)) => {
                return Err("heartbeat timeout".to_string());
            }
        }
    }
    tracing::info!("node session disconnected");
    Ok(())
}

impl Session<'_> {
    async fn forward_event(&self, event: Arc<HubEvent>) -> Result<(), String> {
        match event.as_ref() {
            HubEvent::Market(body) => {
                if let Some(filtered) = filter_market_body(body, &self.subscriptions) {
                    self.sender
                        .send_value(FrameType::MarketDataPush, &filtered)
                        .await?;
                }
            }
            HubEvent::Trade(body) => {
                self.sender.send_value(FrameType::TradePush, body).await?;
            }
            HubEvent::TradeSnapshot(body) => {
                self.sender
                    .send_value(FrameType::TradeSnapshot, body)
                    .await?;
            }
        }
        Ok(())
    }

    async fn handle_frame(&mut self, frame: Frame) -> Result<bool, String> {
        tracing::debug!(
            frame_type = ?frame.frame_type,
            bytes = frame.payload.len(),
            "gateway IPC frame received"
        );
        match frame.frame_type {
            FrameType::Heartbeat => {
                self.sender
                    .send_body(FrameType::HeartbeatAck, &HeartbeatBody {})
                    .await?;
            }
            FrameType::HeartbeatAck => {}
            FrameType::Subscribe => {
                let body: SubscribeBody = decode_body(&frame).map_err(|error| error.to_string())?;
                tracing::debug!(
                    release = body.release,
                    symbols = body.symbols.len(),
                    klines = body.klines.len(),
                    "IPC subscribe"
                );
                let mut ack = SubscribeAckBody {
                    ok: true,
                    error: String::new(),
                };
                if !self.md_present {
                    ack.ok = false;
                    ack.error = "no market-data gateway on this connection".to_string();
                } else {
                    let delta = self.subscriptions.apply(&body);
                    if let Some(md) = self.md {
                        if !delta.released_symbols.is_empty() || !delta.released_klines.is_empty() {
                            md.release(delta.released_symbols, delta.released_klines)
                                .await;
                        }
                        if !delta.added_symbols.is_empty() || !delta.added_klines.is_empty() {
                            md.add(delta.added_symbols, delta.added_klines).await;
                        }
                    }
                }
                self.sender.send_body(FrameType::SubscribeAck, &ack).await?;
            }
            FrameType::Resume => {
                let body: ResumeBody = decode_body(&frame).map_err(|error| error.to_string())?;
                let plan = self
                    .hub
                    .resume(body.epoch, body.md_next_seq, body.td_next_seq)
                    .await;
                self.sender
                    .send_body(FrameType::ResumeAck, &plan.ack)
                    .await?;
                for frame_body in plan.md_frames {
                    if let Some(filtered) = filter_market_body(&frame_body, &self.subscriptions) {
                        self.sender
                            .send_value(FrameType::MarketDataPush, &filtered)
                            .await?;
                    }
                }
                for ReplayTradeFrame { body, snapshot } in plan.td_frames {
                    let frame_type = if snapshot {
                        FrameType::TradeSnapshot
                    } else {
                        FrameType::TradePush
                    };
                    self.sender.send_value(frame_type, &body).await?;
                }
                if plan.ack.td_snapshot_required
                    && let Some(td) = self.td.clone()
                {
                    let hub = self.hub.clone();
                    self.service_tasks.spawn(async move {
                        let (data, ready) = td.snapshot().await;
                        hub.publish_trade_snapshot(data, ready).await;
                    });
                }
            }
            FrameType::Command => {
                let body: CommandBody = decode_body(&frame).map_err(|error| error.to_string())?;
                self.command_tx
                    .send(body)
                    .await
                    .map_err(|_| "command worker stopped".to_string())?;
            }
            FrameType::ServiceRequest => {
                let request: ServiceRequest =
                    decode_body(&frame).map_err(|error| error.to_string())?;
                tracing::debug!(service = %request.service, method = %request.method, "IPC service request");
                let td = self.td.clone();
                let sender = self.sender.clone();
                self.service_tasks.spawn(async move {
                    let (ok, result, error) = if request.service == "auth" {
                        (false, json!({}), "TqAuth is not configured".to_string())
                    } else if let Some(td) = td {
                        match td
                            .service(
                                request.rid.to_string(),
                                request.service.clone(),
                                request.method.clone(),
                                request.params.clone(),
                            )
                            .await
                        {
                            Ok(value) => (true, value, String::new()),
                            Err(error) => (false, json!({}), error),
                        }
                    } else {
                        (
                            false,
                            json!({}),
                            format!("unknown gateway service '{}'", request.service),
                        )
                    };
                    let response = ServiceResponse {
                        rid: request.rid,
                        ok,
                        result,
                        error,
                    };
                    let _ = sender
                        .send_body(FrameType::ServiceResponse, &response)
                        .await;
                });
            }
            FrameType::Goodbye => return Ok(true),
            other => tracing::debug!(?other, "ignoring gateway frame"),
        }
        Ok(false)
    }
}

async fn command_worker(
    mut rx: mpsc::Receiver<CommandBody>,
    td: Option<TdHandle>,
    sender: FrameSender,
) {
    let mut cache: BTreeMap<String, (CommandAckBody, Instant)> = BTreeMap::new();
    let mut order: VecDeque<String> = VecDeque::new();
    while let Some(body) = rx.recv().await {
        let key = format!("{:?}:{}", command_op(&body), body.rid());
        let now = Instant::now();
        prune_cache(&mut cache, &mut order, now);
        let ack = if let Some((cached, _)) = cache.get(&key) {
            cached.clone()
        } else {
            let mut ack = match (&body, &td) {
                (CommandBody::InsertOrder { rid, insert }, Some(td)) => {
                    td.insert(rid.clone(), insert.clone()).await
                }
                (CommandBody::CancelOrder { cancel, .. }, Some(td)) => {
                    td.cancel(cancel.clone()).await
                }
                _ => CommandAckBody {
                    success: false,
                    order_id: body.rid().to_string(),
                    error_msg: "no trading gateway".to_string(),
                },
            };
            if ack.order_id.is_empty() {
                ack.order_id = body.rid().to_string();
            }
            insert_cache(&mut cache, &mut order, key, ack.clone(), Instant::now());
            ack
        };
        if sender.send_body(FrameType::CommandAck, &ack).await.is_err() {
            break;
        }
    }
}

fn prune_cache(
    cache: &mut BTreeMap<String, (CommandAckBody, Instant)>,
    order: &mut VecDeque<String>,
    now: Instant,
) {
    while let Some(key) = order.front() {
        let expired = cache
            .get(key)
            .map(|(_, inserted)| now.duration_since(*inserted) > COMMAND_CACHE_TTL)
            .unwrap_or(true);
        if !expired {
            break;
        }
        let key = order.pop_front().unwrap_or_default();
        cache.remove(&key);
    }
    while cache.len() >= COMMAND_CACHE_MAX_ENTRIES {
        if let Some(key) = order.pop_front() {
            cache.remove(&key);
        } else {
            break;
        }
    }
}

fn insert_cache(
    cache: &mut BTreeMap<String, (CommandAckBody, Instant)>,
    order: &mut VecDeque<String>,
    key: String,
    ack: CommandAckBody,
    now: Instant,
) {
    if cache.insert(key.clone(), (ack, now)).is_none() {
        order.push_back(key);
    }
}

fn command_op(body: &CommandBody) -> &'static str {
    match body {
        CommandBody::InsertOrder { .. } => "InsertOrder",
        CommandBody::CancelOrder { .. } => "CancelOrder",
    }
}

async fn send_direct<W, T>(
    stream: &mut W,
    encoding: FrameEncoding,
    frame_type: FrameType,
    body: &T,
) -> Result<(), String>
where
    W: AsyncWrite + Unpin,
    T: Serialize,
{
    write_body(stream, frame_type, encoding, body)
        .await
        .map_err(|error| format!("send {frame_type:?}: {error}"))
}

#[cfg(test)]
mod tests {
    use super::*;
    use tqsdk_ipc::KlineSub;

    fn kline(symbol: &str, duration_ns: i64, width: i32) -> KlineSub {
        KlineSub {
            symbol: symbol.to_string(),
            duration_ns,
            view_width: width,
        }
    }

    #[test]
    fn subscriptions_are_reference_counted_and_report_transitions() {
        let mut subs = SessionSubscriptions::default();
        let add = SubscribeBody {
            symbols: vec!["SHFE.rb2701".into()],
            klines: vec![kline("SHFE.rb2701", 60, 200)],
            release: false,
        };
        let delta = subs.apply(&add);
        assert_eq!(delta.added_symbols, vec!["SHFE.rb2701"]);
        assert_eq!(delta.added_klines.len(), 1);
        let duplicate = subs.apply(&add);
        assert!(duplicate.added_symbols.is_empty());
        assert!(duplicate.added_klines.is_empty());
        assert_eq!(subs.symbols["SHFE.rb2701"], 2);

        let release = SubscribeBody {
            symbols: vec!["SHFE.rb2701".into()],
            klines: vec![kline("SHFE.rb2701", 60, 200)],
            release: true,
        };
        let delta = subs.apply(&release);
        assert!(delta.released_symbols.is_empty());
        assert!(delta.released_klines.is_empty());
        let delta = subs.apply(&release);
        assert_eq!(delta.released_symbols, vec!["SHFE.rb2701"]);
        assert_eq!(delta.released_klines.len(), 1);
        assert!(!subs.has_any());
    }

    #[test]
    fn market_filter_drops_unsubscribed_symbols() {
        let mut subs = SessionSubscriptions::default();
        subs.apply(&SubscribeBody {
            symbols: vec!["SHFE.rb2701".into()],
            klines: vec![kline("SHFE.rb2701", 60, 200)],
            release: false,
        });
        let body = json!({
            "kind": "Diff",
            "meta": {"epoch": "e", "seq": 1},
            "data": {
                "quotes": {
                    "SHFE.rb2701": {"last_price": 1.0},
                    "SHFE.ag2701": {"last_price": 2.0}
                },
                "klines": {
                    "SHFE.rb2701": {
                        "60": {"reset": false, "bars": []},
                        "300": {"reset": false, "bars": []}
                    },
                    "DCE.m2701": {"60": {"reset": false, "bars": []}}
                }
            }
        });
        let filtered = filter_market_body(&body, &subs).expect("filtered");
        assert!(filtered["data"]["quotes"].get("SHFE.rb2701").is_some());
        assert!(filtered["data"]["quotes"].get("SHFE.ag2701").is_none());
        assert!(
            filtered["data"]["klines"]["SHFE.rb2701"]
                .get("60")
                .is_some()
        );
        assert!(
            filtered["data"]["klines"]["SHFE.rb2701"]
                .get("300")
                .is_none()
        );
        assert!(filtered["data"]["klines"].get("DCE.m2701").is_none());
        assert!(filter_market_body(&body, &SessionSubscriptions::default()).is_none());
    }

    #[test]
    fn command_cache_prunes_expired_and_oversized_entries() {
        let mut cache = BTreeMap::new();
        let mut order = VecDeque::new();
        let ack = CommandAckBody {
            success: true,
            order_id: "r1".into(),
            error_msg: String::new(),
        };
        insert_cache(&mut cache, &mut order, "key".into(), ack, Instant::now());
        prune_cache(
            &mut cache,
            &mut order,
            Instant::now() + COMMAND_CACHE_TTL + Duration::from_secs(1),
        );
        assert!(cache.is_empty());
        for index in 0..COMMAND_CACHE_MAX_ENTRIES + 5 {
            let ack = CommandAckBody {
                success: true,
                order_id: format!("r{index}"),
                error_msg: String::new(),
            };
            insert_cache(
                &mut cache,
                &mut order,
                format!("k{index}"),
                ack,
                Instant::now(),
            );
        }
        prune_cache(&mut cache, &mut order, Instant::now());
        assert!(cache.len() < COMMAND_CACHE_MAX_ENTRIES);
    }
}
