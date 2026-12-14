use std::collections::HashMap;
use std::time::Duration;

use serde::Deserialize;
use serde_json::{Value, json};
use tokio::sync::{mpsc, oneshot};
use tqsdk_ipc::{CancelOrderBody, CommandAckBody, InsertOrderBody};

use crate::config::CtpTdFile;
use crate::ctp_ffi::CtpFfiBridge;
use crate::hub::HubHandle;
use tqsdk_domain::{MarketDataPatch, TradePatch};

#[derive(Debug, Deserialize)]
#[serde(tag = "type", rename_all = "lowercase")]
enum CtpEvent {
    Md {
        #[serde(default)]
        kind: CtpEventKind,
        #[serde(default)]
        data: Value,
    },
    Td {
        #[serde(default)]
        kind: CtpEventKind,
        #[serde(default)]
        data: Value,
    },
    Ack {
        #[serde(default)]
        rid: String,
        #[serde(default)]
        success: bool,
        #[serde(default)]
        order_id: String,
        #[serde(default)]
        error_msg: String,
    },
    Snapshot {
        #[serde(default)]
        data: Value,
        #[serde(default)]
        ready: bool,
    },
    Service {
        #[serde(default)]
        rid: String,
        #[serde(default)]
        ok: bool,
        #[serde(default)]
        result: Value,
        #[serde(default)]
        error: String,
    },
    Error {
        #[serde(default)]
        error: String,
    },
}

impl CtpEvent {
    fn kind(&self) -> &'static str {
        match self {
            Self::Md { .. } => "md",
            Self::Td { .. } => "td",
            Self::Ack { .. } => "ack",
            Self::Snapshot { .. } => "snapshot",
            Self::Service { .. } => "service",
            Self::Error { .. } => "error",
        }
    }
}

#[derive(Debug, Clone, Copy, Default, Deserialize)]
#[serde(rename_all = "lowercase")]
enum CtpEventKind {
    #[default]
    Diff,
    Snapshot,
    Connected,
    Login,
    Disconnected,
    Error,
}

#[derive(Clone)]
pub struct CtpHandle {
    tx: mpsc::Sender<CtpCommand>,
}

enum CtpCommand {
    Subscribe(Vec<String>),
    Release(Vec<String>, Vec<(String, i64)>),
    Insert {
        rid: String,
        order: InsertOrderBody,
        reply: oneshot::Sender<CommandAckBody>,
    },
    Cancel {
        cancel: CancelOrderBody,
        reply: oneshot::Sender<CommandAckBody>,
    },
    Snapshot {
        reply: oneshot::Sender<(Value, bool)>,
    },
    Service {
        rid: String,
        service: String,
        method: String,
        params: Value,
        reply: oneshot::Sender<Result<Value, String>>,
    },
    Shutdown {
        reply: oneshot::Sender<()>,
    },
}

impl CtpHandle {
    pub fn spawn_md(config: CtpTdFile, hub: HubHandle) -> Self {
        Self::spawn(config, hub, true, false)
    }

    pub fn spawn_td(config: CtpTdFile, hub: HubHandle) -> Self {
        Self::spawn(config, hub, false, true)
    }

    fn spawn(mut config: CtpTdFile, hub: HubHandle, enable_md: bool, enable_td: bool) -> Self {
        // CTP MD and TD keep flow files with the same names for a given flow
        // path. Give each API instance a distinct prefix so they cannot
        // truncate each other's session files.
        let suffix = if enable_md { "md" } else { "td" };
        config.flow_path = if config.flow_path.is_empty() {
            format!("/tmp/tqsdk_ctp-{suffix}")
        } else {
            format!("{}-{suffix}", config.flow_path)
        };
        let (tx, rx) = mpsc::channel(512);
        tokio::spawn(run(config, hub, rx, enable_md, enable_td));
        Self { tx }
    }

    pub(crate) async fn shutdown(&self) {
        let (reply, rx) = oneshot::channel();
        if self.tx.send(CtpCommand::Shutdown { reply }).await.is_ok() {
            let _ = tokio::time::timeout(Duration::from_secs(5), rx).await;
        }
    }

    pub async fn subscribe(&self, symbols: Vec<String>) {
        let _ = self.tx.send(CtpCommand::Subscribe(symbols)).await;
    }

    pub async fn release(&self, symbols: Vec<String>, klines: Vec<(String, i64)>) {
        let _ = self.tx.send(CtpCommand::Release(symbols, klines)).await;
    }

    pub async fn insert(&self, rid: String, order: InsertOrderBody) -> CommandAckBody {
        let order_id = rid.clone();
        let (reply, rx) = oneshot::channel();
        if self
            .tx
            .send(CtpCommand::Insert { rid, order, reply })
            .await
            .is_err()
        {
            return ack_error("CTP bridge unavailable", &order_id);
        }
        tokio::time::timeout(Duration::from_secs(15), rx)
            .await
            .ok()
            .and_then(Result::ok)
            .unwrap_or_else(|| ack_error("CTP bridge timeout", &order_id))
    }

    pub async fn cancel(&self, cancel: CancelOrderBody) -> CommandAckBody {
        let order_id = cancel.order_id.clone();
        let (reply, rx) = oneshot::channel();
        if self
            .tx
            .send(CtpCommand::Cancel { cancel, reply })
            .await
            .is_err()
        {
            return ack_error("CTP bridge unavailable", &order_id);
        }
        tokio::time::timeout(Duration::from_secs(15), rx)
            .await
            .ok()
            .and_then(Result::ok)
            .unwrap_or_else(|| ack_error("CTP bridge timeout", &order_id))
    }

    pub async fn snapshot(&self) -> (Value, bool) {
        let (reply, rx) = oneshot::channel();
        if self.tx.send(CtpCommand::Snapshot { reply }).await.is_err() {
            return (json!({}), false);
        }
        // Do not block the IPC session loop longer than the node heartbeat
        // timeout. If CTP is slow, the eventual snapshot event is still
        // published as a trade patch and the node marks itself ready then.
        match tokio::time::timeout(Duration::from_secs(5), rx).await {
            Ok(Ok(snapshot)) => snapshot,
            _ => {
                tracing::warn!("CTP snapshot timed out; continuing without blocking IPC");
                (json!({}), false)
            }
        }
    }

    pub async fn service(
        &self,
        rid: String,
        service: String,
        method: String,
        params: Value,
    ) -> Result<Value, String> {
        let (reply, rx) = oneshot::channel();
        if self
            .tx
            .send(CtpCommand::Service {
                rid,
                service,
                method,
                params,
                reply,
            })
            .await
            .is_err()
        {
            return Err("CTP bridge unavailable".to_string());
        }
        tokio::time::timeout(Duration::from_secs(20), rx)
            .await
            .map_err(|_| "CTP service timeout".to_string())?
            .map_err(|_| "CTP bridge stopped".to_string())?
    }
}

fn ack_error(message: &str, order_id: &str) -> CommandAckBody {
    CommandAckBody {
        success: false,
        order_id: order_id.to_string(),
        error_msg: message.to_string(),
    }
}

async fn run(
    config: CtpTdFile,
    hub: HubHandle,
    mut commands: mpsc::Receiver<CtpCommand>,
    _enable_md: bool,
    _enable_td: bool,
) {
    let config_json = json!({
        "broker_id": config.broker_id,
        "user_id": config.user_id,
        "password": config.password,
        "auth_code": config.auth_code,
        "app_id": config.app_id,
        "td_front": config.td_front,
        "md_front": config.md_front,
        "flow_path": config.flow_path,
        "order_interval_ms": config.order_interval_ms,
        "front_timeout_ms": config.front_timeout_ms,
        "enable_md": _enable_md,
        "enable_td": _enable_td,
    })
    .to_string();
    loop {
        let mut bridge = match CtpFfiBridge::open(&config_json) {
            Ok(bridge) => {
                tracing::info!(
                    enable_md = _enable_md,
                    enable_td = _enable_td,
                    "CTP C ABI bridge started"
                );
                bridge
            }
            Err(error) => {
                tracing::warn!(%error, "CTP C ABI bridge start failed");
                tokio::time::sleep(Duration::from_secs(2)).await;
                continue;
            }
        };
        let mut acks: HashMap<String, oneshot::Sender<CommandAckBody>> = HashMap::new();
        let mut snapshots: Vec<oneshot::Sender<(Value, bool)>> = Vec::new();
        let mut services: HashMap<String, oneshot::Sender<Result<Value, String>>> = HashMap::new();
        let mut shutdown = false;
        let mut shutdown_reply: Option<oneshot::Sender<()>> = None;
        loop {
            acks.retain(|_, sender| !sender.is_closed());
            services.retain(|_, sender| !sender.is_closed());
            tokio::select! {
                event = bridge.recv() => {
                    match event {
                        Some(text) => match serde_json::from_str::<Value>(&text) {
                            Ok(value) => {
                                handle_output(value, &hub, &mut acks, &mut snapshots, &mut services)
                                    .await;
                            }
                            Err(error) => tracing::warn!(%error, "invalid CTP bridge event"),
                        },
                        None => {
                            tracing::warn!("CTP C ABI bridge ended");
                            break;
                        }
                    }
                }
                command = commands.recv() => {
                    let Some(command) = command else {
                        shutdown = true;
                        break;
                    };
                    match command {
                        CtpCommand::Subscribe(symbols) => {
                            tracing::debug!(symbols = symbols.len(), "CTP subscribe requested");
                            if let Err(error) = bridge.subscribe(&symbols) {
                                tracing::warn!(%error, "CTP subscribe failed");
                            }
                        }
                        CtpCommand::Release(symbols, _klines) => {
                            tracing::debug!(symbols = symbols.len(), "CTP release requested");
                            if let Err(error) = bridge.release(&symbols) {
                                tracing::warn!(%error, "CTP release failed");
                            }
                        }
                        CtpCommand::Insert { rid, order, reply } => {
                            tracing::info!(
                                rid = %rid,
                                instrument = %order.instrument_id,
                                direction = ?order.direction,
                                offset = ?order.offset,
                                volume = order.volume,
                                "CTP order insert requested"
                            );
                            let value = serde_json::to_value(&order).unwrap_or_default();
                            acks.insert(rid.clone(), reply);
                            if let Err(error) = bridge.insert_order(&rid, &value)
                                && let Some(reply) = acks.remove(&rid)
                            {
                                let _ = reply.send(ack_error(&error, &rid));
                            }
                        }
                        CtpCommand::Cancel { cancel, reply } => {
                            tracing::info!(order_id = %cancel.order_id, "CTP cancel requested");
                            let order_id = cancel.order_id.clone();
                            let value = json!({
                                "order_id": order_id,
                                "exchange_order_id": cancel.exchange_order_id,
                            });
                            acks.insert(order_id.clone(), reply);
                            if let Err(error) = bridge.cancel_order(&value)
                                && let Some(reply) = acks.remove(&order_id)
                            {
                                let _ = reply.send(ack_error(&error, &order_id));
                            }
                        }
                        CtpCommand::Snapshot { reply } => {
                            tracing::debug!("CTP snapshot requested");
                            snapshots.retain(|sender| !sender.is_closed());
                            let need_request = snapshots.is_empty();
                            snapshots.push(reply);
                            if need_request
                                && let Err(error) = bridge.request_snapshot()
                            {
                                for reply in snapshots.drain(..) {
                                    let _ = reply.send((json!({}), false));
                                }
                                tracing::warn!(%error, "CTP snapshot failed");
                            }
                        }
                        CtpCommand::Service { rid, service, method, params, reply } => {
                            tracing::info!(rid = %rid, service = %service, method = %method, "CTP service requested");
                            services.insert(rid.clone(), reply);
                            let request = json!({
                                "rid": rid,
                                "service": service,
                                "method": method,
                                "params": params,
                            });
                            if let Err(error) = bridge.request_service(&request)
                                && let Some(reply) = services.remove(&rid)
                            {
                                let _ = reply.send(Err(error));
                            }
                        }
                        CtpCommand::Shutdown { reply } => {
                            tracing::info!("CTP bridge shutdown requested");
                            shutdown_reply = Some(reply);
                            shutdown = true;
                            break;
                        }
                    }
                }
            }
        }
        tracing::warn!(
            pending_acks = acks.len(),
            pending_snapshots = snapshots.len(),
            pending_services = services.len(),
            "CTP bridge disconnected"
        );
        for (_, reply) in acks.drain() {
            let _ = reply.send(ack_error("CTP bridge disconnected", ""));
        }
        for reply in snapshots.drain(..) {
            let _ = reply.send((json!({}), false));
        }
        for (_, reply) in services.drain() {
            let _ = reply.send(Err("CTP bridge disconnected".to_string()));
        }
        bridge.close().await;
        if let Some(reply) = shutdown_reply.take() {
            let _ = reply.send(());
        }
        if shutdown {
            return;
        }
        tokio::time::sleep(Duration::from_secs(2)).await;
    }
}

async fn handle_output(
    value: Value,
    hub: &HubHandle,
    acks: &mut HashMap<String, oneshot::Sender<CommandAckBody>>,
    snapshots: &mut Vec<oneshot::Sender<(Value, bool)>>,
    services: &mut HashMap<String, oneshot::Sender<Result<Value, String>>>,
) {
    let event = match serde_json::from_value::<CtpEvent>(value) {
        Ok(event) => event,
        Err(error) => {
            tracing::warn!(%error, "invalid CTP bridge event");
            return;
        }
    };
    tracing::debug!(event = ?event.kind(), "CTP bridge event");
    match event {
        CtpEvent::Md { kind, data } => match kind {
            CtpEventKind::Diff => {
                hub.publish_market_patch(&MarketDataPatch::from_value(&data))
                    .await;
            }
            CtpEventKind::Connected => tracing::info!("CTP MD front connected"),
            CtpEventKind::Login => tracing::info!("CTP MD login accepted"),
            CtpEventKind::Disconnected => {
                tracing::warn!(%data, "CTP MD front disconnected; SDK will reconnect");
            }
            other => tracing::warn!(?other, %data, "CTP MD status event"),
        },
        CtpEvent::Td { kind, data } => match kind {
            CtpEventKind::Diff | CtpEventKind::Snapshot => {
                hub.publish_trade_patch(&TradePatch::from_value(&data))
                    .await;
            }
            CtpEventKind::Connected => {
                tracing::info!("CTP TD front connected; authenticating/login");
                hub.publish_trade_status("connecting").await;
            }
            CtpEventKind::Login => {
                tracing::info!("CTP TD login accepted");
            }
            CtpEventKind::Disconnected => {
                tracing::warn!(%data, "CTP TD front disconnected; marking not ready and waiting for auto-reconnect");
                hub.publish_trade_status("disconnected").await;
            }
            other => {
                tracing::warn!(?other, %data, "CTP TD status event");
                hub.publish_trade_status("login").await;
            }
        },
        CtpEvent::Ack {
            rid,
            success,
            order_id,
            error_msg,
        } => {
            tracing::debug!(
                rid = %rid,
                success,
                order_id = %order_id,
                error = %error_msg,
                "CTP command ack"
            );
            if let Some(reply) = acks.remove(&rid) {
                let _ = reply.send(CommandAckBody {
                    success,
                    order_id: if order_id.is_empty() { rid } else { order_id },
                    error_msg,
                });
            }
        }
        CtpEvent::Snapshot { data, ready } => {
            // When no IPC caller is waiting (for example during an automatic
            // overnight CTP reconnect), publish the fresh snapshot directly so
            // connected nodes refresh account/orders/positions and readiness.
            let has_waiter = !snapshots.is_empty();
            if ready && !has_waiter {
                hub.publish_trade_snapshot(data.clone(), true).await;
            }
            for reply in snapshots.drain(..) {
                let _ = reply.send((data.clone(), ready));
            }
        }
        CtpEvent::Service {
            rid,
            ok,
            result,
            error,
        } => {
            if let Some(reply) = services.remove(&rid) {
                let _ = reply.send(if ok { Ok(result) } else { Err(error) });
            }
        }
        CtpEvent::Error { error } => {
            tracing::warn!(%error, "CTP bridge error");
        }
    }
}
