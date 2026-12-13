use std::collections::HashMap;
use std::time::Duration;

use serde::Deserialize;
use serde_json::{Value, json};
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::process::Command;
use tokio::sync::{mpsc, oneshot};
use tqsdk_ipc::{CancelOrderBody, CommandAckBody, InsertOrderBody};

use crate::config::CtpTdFile;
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

#[derive(Debug, Clone, Copy, Default, Deserialize)]
#[serde(rename_all = "lowercase")]
enum CtpEventKind {
    #[default]
    Diff,
    Snapshot,
    Disconnected,
    Error,
}

#[derive(Clone)]
pub struct CtpShimHandle {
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
}

impl CtpShimHandle {
    pub fn spawn_md(config: CtpTdFile, hub: HubHandle) -> Self {
        Self::spawn(config, hub, true, false)
    }

    pub fn spawn_td(config: CtpTdFile, hub: HubHandle) -> Self {
        Self::spawn(config, hub, false, true)
    }

    fn spawn(config: CtpTdFile, hub: HubHandle, enable_md: bool, enable_td: bool) -> Self {
        let (tx, rx) = mpsc::channel(512);
        tokio::spawn(run(config, hub, rx, enable_md, enable_td));
        Self { tx }
    }

    pub async fn subscribe(&self, symbols: Vec<String>) {
        let _ = self.tx.send(CtpCommand::Subscribe(symbols)).await;
    }

    pub async fn release(&self, symbols: Vec<String>, klines: Vec<(String, i64)>) {
        let _ = self.tx.send(CtpCommand::Release(symbols, klines)).await;
    }

    pub async fn insert(&self, rid: String, order: InsertOrderBody) -> CommandAckBody {
        let (reply, rx) = oneshot::channel();
        if self
            .tx
            .send(CtpCommand::Insert { rid, order, reply })
            .await
            .is_err()
        {
            return ack_error("CTP shim unavailable");
        }
        tokio::time::timeout(Duration::from_secs(15), rx)
            .await
            .ok()
            .and_then(Result::ok)
            .unwrap_or_else(|| ack_error("CTP shim timeout"))
    }

    pub async fn cancel(&self, cancel: CancelOrderBody) -> CommandAckBody {
        let (reply, rx) = oneshot::channel();
        if self
            .tx
            .send(CtpCommand::Cancel { cancel, reply })
            .await
            .is_err()
        {
            return ack_error("CTP shim unavailable");
        }
        tokio::time::timeout(Duration::from_secs(15), rx)
            .await
            .ok()
            .and_then(Result::ok)
            .unwrap_or_else(|| ack_error("CTP shim timeout"))
    }

    pub async fn snapshot(&self) -> (Value, bool) {
        let (reply, rx) = oneshot::channel();
        if self.tx.send(CtpCommand::Snapshot { reply }).await.is_err() {
            return (json!({}), false);
        }
        tokio::time::timeout(Duration::from_secs(30), rx)
            .await
            .ok()
            .and_then(Result::ok)
            .unwrap_or((json!({}), false))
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
            return Err("CTP shim unavailable".to_string());
        }
        tokio::time::timeout(Duration::from_secs(20), rx)
            .await
            .map_err(|_| "CTP service timeout".to_string())?
            .map_err(|_| "CTP shim stopped".to_string())?
    }
}

fn ack_error(message: &str) -> CommandAckBody {
    CommandAckBody {
        success: false,
        order_id: String::new(),
        error_msg: message.to_string(),
    }
}

async fn run(
    config: CtpTdFile,
    hub: HubHandle,
    mut commands: mpsc::Receiver<CtpCommand>,
    enable_md: bool,
    enable_td: bool,
) {
    let shim_path = if !config.shim_path.is_empty() {
        config.shim_path.clone()
    } else {
        std::env::var("TQSDK_CTP_SHIM").unwrap_or_else(|_| "tqsdk-ctp-shim".to_string())
    };
    let config_path =
        std::env::temp_dir().join(format!("tqsdk-ctp-shim-{}.json", std::process::id()));
    if let Err(error) = std::fs::write(
        &config_path,
        json!({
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
            "enable_md": enable_md,
            "enable_td": enable_td,
        })
        .to_string(),
    ) {
        tracing::error!(%error, "failed to write CTP shim config");
        return;
    }

    loop {
        let mut child = match Command::new(&shim_path)
            .arg(&config_path)
            .stdin(std::process::Stdio::piped())
            .stdout(std::process::Stdio::piped())
            .stderr(std::process::Stdio::inherit())
            .kill_on_drop(true)
            .spawn()
        {
            Ok(child) => {
                tracing::info!(path = %shim_path, "CTP shim started");
                child
            }
            Err(error) => {
                tracing::warn!(%error, path = %shim_path, "CTP shim start failed");
                tokio::time::sleep(Duration::from_secs(2)).await;
                continue;
            }
        };
        let Some(mut stdin) = child.stdin.take() else {
            continue;
        };
        let Some(stdout) = child.stdout.take() else {
            continue;
        };
        let mut lines = BufReader::new(stdout).lines();
        let mut acks: HashMap<String, oneshot::Sender<CommandAckBody>> = HashMap::new();
        let mut snapshots: Vec<oneshot::Sender<(Value, bool)>> = Vec::new();
        let mut services: HashMap<String, oneshot::Sender<Result<Value, String>>> = HashMap::new();
        loop {
            tokio::select! {
                line = lines.next_line() => {
                    match line {
                        Ok(Some(line)) => {
                            let Ok(value) = serde_json::from_str::<Value>(&line) else {
                                tracing::warn!(line = %line, "invalid CTP shim output");
                                continue;
                            };
                            handle_output(value, &hub, &mut acks, &mut snapshots, &mut services).await;
                        }
                        Ok(None) => {
                            tracing::warn!("CTP shim closed");
                            break;
                        }
                        Err(error) => {
                            tracing::warn!(%error, "CTP shim read failed");
                            break;
                        }
                    }
                }
                command = commands.recv() => {
                    let Some(command) = command else {
                        let _ = child.kill().await;
                        return;
                    };
                    let payload = match command {
                        CtpCommand::Subscribe(symbols) => json!({"op":"subscribe","symbols":symbols}),
                        CtpCommand::Release(symbols, klines) => json!({"op":"release","symbols":symbols,"klines":klines}),
                        CtpCommand::Insert { rid, order, reply } => {
                            acks.insert(rid.clone(), reply);
                            json!({"op":"insert","rid":rid,"order":order})
                        }
                        CtpCommand::Cancel { cancel, reply } => {
                            acks.insert(cancel.order_id.clone(), reply);
                            json!({"op":"cancel","order_id":cancel.order_id,"exchange_order_id":cancel.exchange_order_id})
                        }
                        CtpCommand::Snapshot { reply } => {
                            snapshots.push(reply);
                            json!({"op":"snapshot"})
                        }
                        CtpCommand::Service { rid, service, method, params, reply } => {
                            services.insert(rid.clone(), reply);
                            json!({"op":"service","rid":rid,"service":service,"method":method,"params":params})
                        }
                    };
                    let mut text = serde_json::to_string(&payload).unwrap_or_default();
                    text.push('\n');
                    if let Err(error) = stdin.write_all(text.as_bytes()).await {
                        tracing::warn!(%error, "CTP shim write failed");
                        break;
                    }
                    if let Err(error) = stdin.flush().await {
                        tracing::warn!(%error, "CTP shim flush failed");
                        break;
                    }
                }
                _ = child.wait() => {
                    tracing::warn!("CTP shim exited");
                    break;
                }
            }
        }
        for (_, reply) in acks.drain() {
            let _ = reply.send(ack_error("CTP shim disconnected"));
        }
        for reply in snapshots.drain(..) {
            let _ = reply.send((json!({}), false));
        }
        for (_, reply) in services.drain() {
            let _ = reply.send(Err("CTP shim disconnected".to_string()));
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
            tracing::warn!(%error, "invalid CTP shim event");
            return;
        }
    };
    match event {
        CtpEvent::Md { kind, data } => {
            if matches!(kind, CtpEventKind::Diff) {
                hub.publish_market_patch(&MarketDataPatch::from_value(&data))
                    .await;
            }
        }
        CtpEvent::Td { kind, data } => {
            if matches!(kind, CtpEventKind::Diff | CtpEventKind::Snapshot) {
                hub.publish_trade_patch(&TradePatch::from_value(&data))
                    .await;
            }
        }
        CtpEvent::Ack {
            rid,
            success,
            order_id,
            error_msg,
        } => {
            if let Some(reply) = acks.remove(&rid) {
                let _ = reply.send(CommandAckBody {
                    success,
                    order_id: if order_id.is_empty() { rid } else { order_id },
                    error_msg,
                });
            }
        }
        CtpEvent::Snapshot { data, ready } => {
            if let Some(reply) = snapshots.pop() {
                let _ = reply.send((data, ready));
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
            tracing::warn!(%error, "CTP shim error");
        }
    }
}
