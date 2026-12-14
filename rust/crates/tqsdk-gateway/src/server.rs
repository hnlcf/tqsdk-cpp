use std::collections::{BTreeMap, BTreeSet};
use std::sync::Arc;
use std::time::Instant;

use serde::Serialize;
use serde_json::{Value, json};
use tokio::io::{AsyncRead, AsyncWrite};
use tokio::net::TcpListener;
use tokio::sync::mpsc;
use tokio_rustls::TlsAcceptor;
use tqsdk_ipc::{
    CommandAckBody, CommandBody, Frame, FrameEncoding, FrameType, HeartbeatBody, HelloAckBody,
    HelloBody, PROTOCOL_VERSION, ROLE_GATEWAY, ROLE_NODE, ResumeBody, ServiceRequest,
    ServiceResponse, SubscribeAckBody, SubscribeBody, decode_body, read_frame, write_body,
};

use crate::config::{LoadedGatewayConfig, MdRuntimeConfig, TdRuntimeConfig};
use crate::hub::{HubEvent, HubHandle};
use crate::md::{MdHandle, run_mock};
use crate::td::TdHandle;

#[derive(Debug, Default)]
struct SessionSubscriptions {
    symbols: BTreeSet<String>,
    klines: BTreeMap<(String, i64), i32>,
}

struct SessionContext<'a> {
    config: &'a LoadedGatewayConfig,
    hub: &'a HubHandle,
    td: &'a Option<TdHandle>,
    md: &'a Option<MdHandle>,
    md_present: bool,
    subscriptions: &'a mut SessionSubscriptions,
    command_cache: &'a mut BTreeMap<String, CommandAckBody>,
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

    match config.ipc.transport.clone() {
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
            loop {
                let (stream, peer) = listener
                    .accept()
                    .await
                    .map_err(|error| format!("accept: {error}"))?;
                let config = config.clone();
                let hub = hub.clone();
                let td = td.clone();
                let md = md.clone();
                let acceptor = acceptor.clone();
                tokio::spawn(async move {
                    tracing::debug!(%peer, "IPC TCP connection accepted");
                    let result = match acceptor {
                        Some(acceptor) => match acceptor.accept(stream).await {
                            Ok(stream) => {
                                serve_session(stream, config, hub, td, md, md_present).await
                            }
                            Err(error) => Err(format!("IPC TLS accept: {error}")),
                        },
                        None => serve_session(stream, config, hub, td, md, md_present).await,
                    };
                    if let Err(error) = result {
                        tracing::warn!(%error, "gateway session ended");
                    }
                });
            }
        }
        tqsdk_ipc::Transport::Uds { socket } => {
            let _ = std::fs::remove_file(&socket);
            let listener = tokio::net::UnixListener::bind(&socket)
                .map_err(|error| format!("bind uds {}: {error}", socket.display()))?;
            tracing::info!(socket = %socket.display(), "rust gateway listening");
            loop {
                let (stream, _peer) = listener
                    .accept()
                    .await
                    .map_err(|error| format!("accept: {error}"))?;
                let config = config.clone();
                let hub = hub.clone();
                let td = td.clone();
                let md = md.clone();
                tokio::spawn(async move {
                    if let Err(error) = serve_session(stream, config, hub, td, md, md_present).await
                    {
                        tracing::warn!(%error, "gateway session ended");
                    }
                });
            }
        }
    }
}

async fn serve_session<S: GatewayStream + 'static>(
    mut stream: S,
    config: Arc<LoadedGatewayConfig>,
    hub: HubHandle,
    td: Option<TdHandle>,
    md: Option<MdHandle>,
    md_present: bool,
) -> Result<(), String> {
    let hello = HelloBody {
        version: PROTOCOL_VERSION,
        role: ROLE_GATEWAY.to_string(),
        name: config.ipc.name.clone(),
    };
    send_body(&mut stream, config.ipc.encoding, FrameType::Hello, &hello).await?;

    let handshake_deadline = tokio::time::Instant::now() + config.ipc.handshake_timeout;
    let mut handshake = false;
    while !handshake {
        let frame = tokio::time::timeout_at(handshake_deadline, read_frame(&mut stream))
            .await
            .map_err(|_| "handshake timeout".to_string())?
            .map_err(|error| format!("handshake read: {error}"))?;
        match frame.frame_type {
            FrameType::Hello => {
                let hello: HelloBody = decode_body(&frame).map_err(|error| error.to_string())?;
                if hello.version != PROTOCOL_VERSION || hello.role != ROLE_NODE {
                    send_body(
                        &mut stream,
                        config.ipc.encoding,
                        FrameType::HelloAck,
                        &HelloAckBody {
                            ok: false,
                            error: "role/version mismatch".to_string(),
                        },
                    )
                    .await?;
                    return Err("node hello rejected".to_string());
                }
                send_body(
                    &mut stream,
                    config.ipc.encoding,
                    FrameType::HelloAck,
                    &HelloAckBody {
                        ok: true,
                        error: String::new(),
                    },
                )
                .await?;
                tracing::info!(
                    peer = %hello.name,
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

    // Decode on a dedicated reader task. The session's select loop must never
    // cancel a partially-read frame future; otherwise the next frame starts
    // at a byte offset and the length prefix is misread.
    let (mut reader, mut writer) = tokio::io::split(stream);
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

    let mut subscriptions = SessionSubscriptions::default();
    let mut events = hub.subscribe();
    let mut heartbeat = tokio::time::interval(config.ipc.heartbeat_interval);
    heartbeat.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
    let mut last_rx = Instant::now();
    let mut command_cache: BTreeMap<String, CommandAckBody> = BTreeMap::new();

    loop {
        tokio::select! {
            frame = frame_rx.recv() => {
                let Some(frame) = frame else {
                    return Err("IPC reader closed".to_string());
                };
                last_rx = Instant::now();
                let mut context = SessionContext {
                    config: &config,
                    hub: &hub,
                    td: &td,
                    md: &md,
                    md_present,
                    subscriptions: &mut subscriptions,
                    command_cache: &mut command_cache,
                };
                if handle_frame(&mut writer, &mut context, frame).await? {
                    break;
                }
            }
            event = events.recv() => {
                match event {
                    Ok(event) => {
                        match event.as_ref() {
                            HubEvent::Market(body) => {
                                if md_matches(body, &subscriptions) {
                                    send_value(&mut writer, config.ipc.encoding, FrameType::MarketDataPush, body).await?;
                                } else {
                                    tracing::debug!(
                                        symbols = ?body
                                            .get("data")
                                            .and_then(|data| data.get("quotes"))
                                            .and_then(serde_json::Value::as_object)
                                            .map(|quotes| quotes.keys().cloned().collect::<Vec<_>>()),
                                        "market event does not match session subscriptions"
                                    );
                                }
                            }
                            HubEvent::Trade(body) => {
                                send_value(&mut writer, config.ipc.encoding, FrameType::TradePush, body).await?;
                            }
                            _ => {}
                        }
                    }
                    Err(tokio::sync::broadcast::error::RecvError::Lagged(_)) => {
                        // Replay/resync is handled by the node after reconnect.
                        continue;
                    }
                    Err(tokio::sync::broadcast::error::RecvError::Closed) => break,
                }
            }
            _ = heartbeat.tick() => {
                if last_rx.elapsed() > config.ipc.heartbeat_timeout {
                    return Err("heartbeat timeout".to_string());
                }
                send_body(&mut writer, config.ipc.encoding, FrameType::Heartbeat, &HeartbeatBody {}).await?;
            }
        }
    }
    reader_task.abort();
    tracing::info!("node session disconnected");
    Ok(())
}

async fn handle_frame<W: AsyncWrite + Unpin>(
    writer: &mut W,
    context: &mut SessionContext<'_>,
    frame: Frame,
) -> Result<bool, String> {
    let SessionContext {
        config,
        hub,
        td,
        md,
        md_present,
        subscriptions,
        command_cache,
    } = context;
    tracing::debug!(
        frame_type = ?frame.frame_type,
        bytes = frame.payload.len(),
        "gateway IPC frame received"
    );
    match frame.frame_type {
        FrameType::Heartbeat => {
            send_body(
                writer,
                config.ipc.encoding,
                FrameType::HeartbeatAck,
                &HeartbeatBody {},
            )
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
            if !*md_present {
                ack.ok = false;
                ack.error = "no market-data gateway on this connection".to_string();
            } else {
                if body.release {
                    for symbol in &body.symbols {
                        subscriptions.symbols.remove(symbol);
                    }
                    for kline in &body.klines {
                        subscriptions
                            .klines
                            .remove(&(kline.symbol.clone(), kline.duration_ns));
                    }
                } else {
                    for symbol in &body.symbols {
                        if !symbol.is_empty() {
                            subscriptions.symbols.insert(symbol.clone());
                        }
                    }
                    for kline in &body.klines {
                        if !kline.symbol.is_empty() && kline.duration_ns > 0 {
                            subscriptions.klines.insert(
                                (kline.symbol.clone(), kline.duration_ns),
                                kline.view_width.max(200),
                            );
                        }
                    }
                }
            }
            if ack.ok
                && let Some(md) = md
            {
                if body.release {
                    md.release(
                        body.symbols.clone(),
                        body.klines
                            .iter()
                            .map(|kline| (kline.symbol.clone(), kline.duration_ns))
                            .collect(),
                    )
                    .await;
                } else {
                    md.add(
                        body.symbols.clone(),
                        body.klines
                            .iter()
                            .map(|kline| {
                                (
                                    kline.symbol.clone(),
                                    kline.duration_ns,
                                    kline.view_width.max(200),
                                )
                            })
                            .collect(),
                    )
                    .await;
                }
            }
            send_body(writer, config.ipc.encoding, FrameType::SubscribeAck, &ack).await?;
        }
        FrameType::Resume => {
            let body: ResumeBody = decode_body(&frame).map_err(|error| error.to_string())?;
            let plan = hub
                .resume(body.epoch, body.md_next_seq, body.td_next_seq)
                .await;
            send_body(writer, config.ipc.encoding, FrameType::ResumeAck, &plan.ack).await?;
            for frame_body in plan.md_frames {
                if md_matches(&frame_body, subscriptions) {
                    send_value(
                        writer,
                        config.ipc.encoding,
                        FrameType::MarketDataPush,
                        &frame_body,
                    )
                    .await?;
                }
            }
            for frame_body in plan.td_frames {
                send_value(
                    writer,
                    config.ipc.encoding,
                    FrameType::TradePush,
                    &frame_body,
                )
                .await?;
            }
            if plan.ack.td_snapshot_required
                && let Some(td) = td
            {
                let (data, ready) = td.snapshot().await;
                let (epoch, seq) = hub.snapshot_seq().await;
                let body = json!({
                    "meta": {"epoch": epoch, "seq": seq},
                    "ready": ready,
                    "data": data,
                });
                send_value(writer, config.ipc.encoding, FrameType::TradeSnapshot, &body).await?;
            }
        }
        FrameType::Command => {
            let body: CommandBody = decode_body(&frame).map_err(|error| error.to_string())?;
            let key = format!("{:?}:{}", command_op(&body), body.rid());
            let ack = if let Some(cached) = command_cache.get(&key) {
                cached.clone()
            } else {
                let ack = match (&body, td) {
                    (CommandBody::InsertOrder { rid, insert }, Some(td)) => {
                        td.insert(rid.clone(), insert.clone()).await
                    }
                    (CommandBody::CancelOrder { rid, cancel }, Some(td)) => {
                        let _ = rid;
                        td.cancel(cancel.clone()).await
                    }
                    _ => CommandAckBody {
                        success: false,
                        order_id: body.rid().to_string(),
                        error_msg: "no trading gateway".to_string(),
                    },
                };
                command_cache.insert(key, ack.clone());
                ack
            };
            send_body(writer, config.ipc.encoding, FrameType::CommandAck, &ack).await?;
        }
        FrameType::ServiceRequest => {
            let request: ServiceRequest = decode_body(&frame).map_err(|error| error.to_string())?;
            tracing::debug!(service = %request.service, method = %request.method, "IPC service request");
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
            send_body(
                writer,
                config.ipc.encoding,
                FrameType::ServiceResponse,
                &response,
            )
            .await?;
        }
        FrameType::Goodbye => return Ok(true),
        _ => {
            tracing::debug!(frame_type = ?frame.frame_type, "ignoring gateway frame");
        }
    }
    Ok(false)
}

fn command_op(body: &CommandBody) -> &'static str {
    match body {
        CommandBody::InsertOrder { .. } => "InsertOrder",
        CommandBody::CancelOrder { .. } => "CancelOrder",
    }
}

fn md_matches(body: &Value, subscriptions: &SessionSubscriptions) -> bool {
    let Some(data) = body.get("data") else {
        return false;
    };
    if let Some(quotes) = data.get("quotes").and_then(serde_json::Value::as_object)
        && quotes
            .keys()
            .any(|symbol| subscriptions.symbols.contains(symbol))
    {
        return true;
    }
    if let Some(klines) = data.get("klines").and_then(serde_json::Value::as_object) {
        for (symbol, durations) in klines {
            let Some(durations) = durations.as_object() else {
                continue;
            };
            for duration in durations.keys() {
                if let Ok(duration) = duration.parse::<i64>()
                    && subscriptions
                        .klines
                        .contains_key(&(symbol.clone(), duration))
                {
                    return true;
                }
            }
        }
    }
    false
}

async fn send_body<W, T>(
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

async fn send_value<W: AsyncWrite + Unpin>(
    stream: &mut W,
    encoding: FrameEncoding,
    frame_type: FrameType,
    body: &Value,
) -> Result<(), String> {
    write_body(stream, frame_type, encoding, body)
        .await
        .map_err(|error| format!("send {frame_type:?}: {error}"))
}
