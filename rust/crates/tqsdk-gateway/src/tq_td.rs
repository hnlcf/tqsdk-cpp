use serde_json::{Map, Value, json};
use tokio::sync::{mpsc, oneshot};
use tqsdk_domain::{TradePatch, TradingState};
use tqsdk_ipc::{CancelOrderBody, CommandAckBody, Direction, InsertOrderBody, Offset};

use crate::config::TqTdFile;
use crate::hub::HubHandle;
use crate::tq_protocol::TqRequest;
use crate::tq_ws::TqWs;

const TQ_TD_SNAPSHOT_TIMEOUT: std::time::Duration = std::time::Duration::from_secs(5);

#[derive(Clone)]
pub struct TqTdHandle {
    tx: mpsc::Sender<TqTdCommand>,
}

enum TqTdCommand {
    Insert {
        rid: String,
        insert: InsertOrderBody,
        reply: oneshot::Sender<CommandAckBody>,
    },
    Cancel {
        cancel: CancelOrderBody,
        reply: oneshot::Sender<CommandAckBody>,
    },
    Snapshot {
        reply: oneshot::Sender<(Value, bool)>,
    },
}

impl TqTdHandle {
    pub fn spawn(config: TqTdFile, hub: HubHandle) -> Self {
        let (tx, rx) = mpsc::channel(256);
        tokio::spawn(run_tq_td(config, hub, rx));
        Self { tx }
    }

    pub async fn insert(&self, rid: String, insert: InsertOrderBody) -> CommandAckBody {
        let (reply, rx) = oneshot::channel();
        if self
            .tx
            .send(TqTdCommand::Insert { rid, insert, reply })
            .await
            .is_err()
        {
            return ack_error("TQ trading gateway unavailable");
        }
        rx.await
            .unwrap_or_else(|_| ack_error("TQ trading gateway unavailable"))
    }

    pub async fn cancel(&self, cancel: CancelOrderBody) -> CommandAckBody {
        let (reply, rx) = oneshot::channel();
        if self
            .tx
            .send(TqTdCommand::Cancel { cancel, reply })
            .await
            .is_err()
        {
            return ack_error("TQ trading gateway unavailable");
        }
        rx.await
            .unwrap_or_else(|_| ack_error("TQ trading gateway unavailable"))
    }

    pub async fn snapshot(&self) -> (Value, bool) {
        let (reply, rx) = oneshot::channel();
        if self.tx.send(TqTdCommand::Snapshot { reply }).await.is_err() {
            return (json!({}), false);
        }
        match tokio::time::timeout(TQ_TD_SNAPSHOT_TIMEOUT, rx).await {
            Ok(Ok(snapshot)) => snapshot,
            Ok(Err(_)) => (json!({}), false),
            Err(_) => {
                tracing::warn!(
                    timeout_secs = TQ_TD_SNAPSHOT_TIMEOUT.as_secs(),
                    "TQ TD snapshot timed out; continuing without blocking IPC"
                );
                (json!({}), false)
            }
        }
    }
}

fn ack_error(message: &str) -> CommandAckBody {
    CommandAckBody {
        success: false,
        order_id: String::new(),
        error_msg: message.to_string(),
    }
}

struct TqState {
    trading: TradingState,
    ready: bool,
    pending_snapshots: Vec<oneshot::Sender<(Value, bool)>>,
}

impl TqState {
    fn snapshot(&self, account_key: &str) -> Value {
        json!({
            "trade": {
                account_key: {
                    "user": {
                        "accounts": {"CNY": self.trading.account_json()},
                        "orders": self.trading.orders_json(),
                        "trades": self.trading.trades_json(),
                        "positions": self.trading.positions_json(false),
                    }
                }
            }
        })
    }

    fn apply_slice(&mut self, slice: &Value, account_key: &str) -> Option<Value> {
        let trade = slice.get("trade")?.as_object()?;
        let mut normalized = Map::new();
        for node in trade.values() {
            let user = if node.get("user").is_some() {
                node.clone()
            } else {
                json!({"user": node})
            };
            normalized.insert(account_key.to_string(), user);
        }
        let normalized = json!({"trade": normalized});
        let changed = self.trading.apply_diff(&normalized, false);
        if self.ready && !changed.is_empty() {
            return Some(normalized);
        }
        None
    }

    fn complete(&mut self, slice: &Value, account_key: &str) {
        if self.ready || !trade_complete(slice) {
            return;
        }
        self.ready = true;
        let snapshot = self.snapshot(account_key);
        for reply in self.pending_snapshots.drain(..) {
            let _ = reply.send((snapshot.clone(), true));
        }
    }
}

async fn run_tq_td(config: TqTdFile, hub: HubHandle, mut commands: mpsc::Receiver<TqTdCommand>) {
    let mut state = TqState {
        trading: TradingState::default(),
        ready: false,
        pending_snapshots: Vec::new(),
    };
    let account_key = if config.account_id.is_empty() {
        "default".to_string()
    } else {
        config.account_id.clone()
    };
    loop {
        let mut ws = match TqWs::connect_url(&config.td_url, None).await {
            Ok(ws) => {
                tracing::info!(url = %config.td_url, "TQ TD connected");
                ws
            }
            Err(error) => {
                tracing::warn!(%error, "TQ TD connect failed");
                tokio::time::sleep(std::time::Duration::from_secs(2)).await;
                continue;
            }
        };
        if send_login(&mut ws, &config).await.is_err() {
            tokio::time::sleep(std::time::Duration::from_secs(2)).await;
            continue;
        }
        state.ready = false;
        loop {
            tokio::select! {
                message = ws.recv_message() => {
                    match message {
                        Ok(message) => {
                            match message {
                                crate::tq_protocol::TqMessage::RtnData { data } => {
                                    for slice in &data {
                                        if let Some(diff) = state.apply_slice(slice, &account_key) {
                                            hub.publish_trade_patch(&TradePatch::from_value(&diff)).await;
                                        }
                                        state.complete(slice, &account_key);
                                    }
                                }
                                crate::tq_protocol::TqMessage::RspLogin { code, msg }
                                    if code != 0 =>
                                {
                                    tracing::warn!(code, msg = %msg, "TQ TD login rejected");
                                }
                                crate::tq_protocol::TqMessage::RspLogin { code, msg } => {
                                    tracing::info!(code, msg = %msg, "TQ TD login successful");
                                }
                                _ => {
                                    tracing::warn!(message = ?message, "TQ TD unexpected message");
                                }
                            }
                            let _ = ws.send_request(&TqRequest::PeekMessage).await;
                        }
                        Err(error) => {
                            tracing::warn!(%error, "TQ TD frame failed");
                            break;
                        }
                    }
                }
                command = commands.recv() => {
                    match command {
                        Some(TqTdCommand::Insert { rid, insert, reply }) => {
                            let result = send_insert(&mut ws, &config, &rid, &insert).await;
                            let _ = reply.send(match result {
                                Ok(()) => CommandAckBody { success: true, order_id: rid, error_msg: String::new() },
                                Err(error) => CommandAckBody { success: false, order_id: rid, error_msg: error },
                            });
                        }
                        Some(TqTdCommand::Cancel { cancel, reply }) => {
                            let result = send_cancel(&mut ws, &config, &cancel).await;
                            let _ = reply.send(match result {
                                Ok(()) => CommandAckBody { success: true, order_id: cancel.order_id, error_msg: String::new() },
                                Err(error) => CommandAckBody { success: false, order_id: cancel.order_id, error_msg: error },
                            });
                        }
                        Some(TqTdCommand::Snapshot { reply }) => {
                            let value = state.snapshot(&account_key);
                            if state.ready {
                                let _ = reply.send((value, true));
                            } else {
                                state.pending_snapshots.push(reply);
                            }
                        }
                        None => return,
                    }
                }
            }
        }
        tracing::warn!("TQ TD disconnected; reconnecting");
        tokio::time::sleep(std::time::Duration::from_secs(2)).await;
    }
}

async fn send_login(ws: &mut TqWs, config: &TqTdFile) -> Result<(), String> {
    ws.send_request(&TqRequest::ReqLogin {
        bid: config.broker_name.clone(),
        user_name: config.account_id.clone(),
        password: config.password.clone(),
        client_app_id: "tqsdk-gw-rs".to_string(),
        broker_id: (!config.broker_id.is_empty()).then(|| config.broker_id.clone()),
        front: (!config.front_url.is_empty()).then(|| config.front_url.clone()),
    })
    .await?;
    ws.send_request(&TqRequest::ConfirmSettlement).await?;
    ws.send_request(&TqRequest::PeekMessage).await
}

async fn send_insert(
    ws: &mut TqWs,
    config: &TqTdFile,
    rid: &str,
    insert: &InsertOrderBody,
) -> Result<(), String> {
    let (exchange, instrument) = split_instrument(&insert.instrument_id, &insert.exchange_id);
    ws.send_request(&TqRequest::InsertOrder {
        user_id: config.account_id.clone(),
        order_id: rid.to_string(),
        exchange_id: exchange,
        instrument_id: instrument,
        direction: insert.direction,
        offset: insert.offset,
        volume: insert.volume,
        price_type: insert.price_type,
        limit_price: (insert.price_type == tqsdk_ipc::PriceType::LIMIT)
            .then_some(insert.limit_price)
            .flatten()
            .filter(|price| price.is_finite() && *price > 0.0),
        time_condition: insert.time_cond,
        volume_condition: insert.volume_cond,
        offset_leg2: (!insert.offset_leg2.is_empty()).then(|| insert.offset_leg2.clone()),
    })
    .await
}

async fn send_cancel(
    ws: &mut TqWs,
    config: &TqTdFile,
    cancel: &CancelOrderBody,
) -> Result<(), String> {
    ws.send_request(&TqRequest::CancelOrder {
        user_id: config.account_id.clone(),
        order_id: cancel.order_id.clone(),
    })
    .await
}

fn split_instrument(instrument_id: &str, exchange_id: &str) -> (String, String) {
    match instrument_id.split_once('.') {
        Some((exchange, instrument)) => (
            if exchange_id.is_empty() {
                exchange.to_string()
            } else {
                exchange_id.to_string()
            },
            instrument.to_string(),
        ),
        None => (exchange_id.to_string(), instrument_id.to_string()),
    }
}

fn trade_complete(value: &Value) -> bool {
    match value {
        Value::Object(object) => {
            if object.get("trade_more_data").and_then(Value::as_bool) == Some(false) {
                return true;
            }
            object.values().any(trade_complete)
        }
        Value::Array(values) => values.iter().any(trade_complete),
        _ => false,
    }
}

// Keep enum names in the wire values exact even when the compiler warns about
// matching variants in future adapter code.
#[allow(dead_code)]
fn _direction_name(direction: Direction) -> &'static str {
    match direction {
        Direction::BUY => "BUY",
        Direction::SELL => "SELL",
    }
}

#[allow(dead_code)]
fn _offset_name(offset: Offset) -> &'static str {
    match offset {
        Offset::OPEN => "OPEN",
        Offset::CLOSE => "CLOSE",
        Offset::CLOSETODAY => "CLOSETODAY",
        Offset::CLOSEYESTERDAY => "CLOSEYESTERDAY",
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn state() -> TqState {
        TqState {
            trading: TradingState::default(),
            ready: false,
            pending_snapshots: Vec::new(),
        }
    }

    #[test]
    fn split_instrument_prefers_qualified_symbol_and_explicit_exchange() {
        assert_eq!(
            split_instrument("SHFE.rb2701", ""),
            ("SHFE".to_string(), "rb2701".to_string())
        );
        assert_eq!(
            split_instrument("SHFE.rb2701", "INE"),
            ("INE".to_string(), "rb2701".to_string())
        );
        assert_eq!(
            split_instrument("rb2701", "SHFE"),
            ("SHFE".to_string(), "rb2701".to_string())
        );
        assert_eq!(
            split_instrument("rb2701", ""),
            (String::new(), "rb2701".to_string())
        );
    }

    #[test]
    fn trade_complete_finds_nested_false_flag() {
        assert!(!trade_complete(&json!({})));
        assert!(!trade_complete(&json!({"trade_more_data": true})));
        assert!(trade_complete(&json!({"trade_more_data": false})));
        assert!(trade_complete(&json!({
            "data": [{"trade": {"user": {"trade_more_data": false}}}]
        })));
    }

    #[test]
    fn apply_slice_normalizes_legacy_and_wrapped_account_nodes() {
        let mut state = state();
        assert!(state.apply_slice(&json!({"quotes": {}}), "acct").is_none());
        assert!(
            state
                .apply_slice(
                    &json!({"trade": {"source": {"accounts": {"CNY": {"balance": 1000.0}}}}}),
                    "acct"
                )
                .is_none()
        );
        assert_eq!(
            state.snapshot("acct")["trade"]["acct"]["user"]["accounts"]["CNY"]["balance"],
            1000.0
        );
        state.ready = true;
        let diff = state
            .apply_slice(
                &json!({"trade": {"source": {"user": {
                    "accounts": {"CNY": {"available": 900.0}},
                    "orders": {"r1": {"status": "ALIVE", "volume_orign": 2}}
                }}}}),
                "acct",
            )
            .expect("diff");
        assert_eq!(
            diff["trade"]["acct"]["user"]["orders"]["r1"]["status"],
            "ALIVE"
        );
        assert_eq!(
            diff["trade"]["acct"]["user"]["orders"]["r1"]["volume_orign"],
            2
        );
        let snapshot = state.snapshot("acct");
        assert_eq!(
            snapshot["trade"]["acct"]["user"]["accounts"]["CNY"]["available"],
            900.0
        );
        assert_eq!(
            snapshot["trade"]["acct"]["user"]["orders"]["r1"]["status"],
            "ALIVE"
        );
    }

    #[tokio::test]
    async fn complete_resolves_pending_snapshot_once() {
        let mut state = state();
        let (tx, mut rx) = oneshot::channel();
        state.pending_snapshots.push(tx);
        let partial = json!({"trade": {"acct": {"trade_more_data": true}}});
        state.complete(&partial, "acct");
        assert!(!state.ready);
        assert!(state.pending_snapshots.len() == 1);
        let done = json!({
            "trade": {"acct": {"user": {"orders": {"r1": {"status": "FINISHED"}}}}},
            "trade_more_data": false
        });
        state.apply_slice(&done, "acct");
        state.complete(&done, "acct");
        assert!(state.ready);
        assert!(state.pending_snapshots.is_empty());
        let (snapshot, ready) = rx.try_recv().expect("snapshot reply");
        assert!(ready);
        assert_eq!(
            snapshot["trade"]["acct"]["user"]["orders"]["r1"]["status"],
            "FINISHED"
        );
    }
}
