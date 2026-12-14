use serde_json::{Map, Value, json};
use tokio::sync::{mpsc, oneshot};
use tqsdk_domain::{TradePatch, TradingState};
use tqsdk_ipc::{CancelOrderBody, CommandAckBody, Direction, InsertOrderBody, Offset};

use std::time::Duration;

use crate::config::TqTdFile;
use crate::hub::HubHandle;
use crate::tq_protocol::{TqMessage, TqRequest};
use crate::tq_ws::TqWs;

const TQ_TD_SNAPSHOT_TIMEOUT: std::time::Duration = std::time::Duration::from_secs(5);
const TQ_TD_COMMAND_TIMEOUT: std::time::Duration = std::time::Duration::from_secs(15);

#[cfg(test)]
const RECONNECT_DELAY: std::time::Duration = std::time::Duration::from_millis(40);
#[cfg(not(test))]
const RECONNECT_DELAY: std::time::Duration = std::time::Duration::from_secs(2);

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
        let rid_for_error = rid.clone();
        if self
            .tx
            .send(TqTdCommand::Insert { rid, insert, reply })
            .await
            .is_err()
        {
            return ack_error("TQ trading gateway unavailable", &rid_for_error);
        }
        match tokio::time::timeout(TQ_TD_COMMAND_TIMEOUT, rx).await {
            Ok(Ok(ack)) => ack,
            Ok(Err(_)) => ack_error("TQ trading gateway unavailable", &rid_for_error),
            Err(_) => ack_error("TQ trading gateway command timeout", &rid_for_error),
        }
    }

    pub async fn cancel(&self, cancel: CancelOrderBody) -> CommandAckBody {
        let order_id = cancel.order_id.clone();
        let (reply, rx) = oneshot::channel();
        if self
            .tx
            .send(TqTdCommand::Cancel { cancel, reply })
            .await
            .is_err()
        {
            return ack_error("TQ trading gateway unavailable", &order_id);
        }
        match tokio::time::timeout(TQ_TD_COMMAND_TIMEOUT, rx).await {
            Ok(Ok(ack)) => ack,
            Ok(Err(_)) => ack_error("TQ trading gateway unavailable", &order_id),
            Err(_) => ack_error("TQ trading gateway command timeout", &order_id),
        }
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

fn ack_error(message: &str, order_id: &str) -> CommandAckBody {
    CommandAckBody {
        success: false,
        order_id: order_id.to_string(),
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
        let mut merged_user = Map::new();
        for node in trade.values() {
            let Some(node_object) = node.as_object() else {
                continue;
            };
            let user = node_object
                .get("user")
                .and_then(Value::as_object)
                .unwrap_or(node_object);
            merge_json_objects(&mut merged_user, user);
        }
        if merged_user.is_empty() {
            return None;
        }
        let mut normalized = Map::new();
        normalized.insert(
            account_key.to_string(),
            json!({"user": Value::Object(merged_user)}),
        );
        let normalized = json!({"trade": normalized});
        let changed = self.trading.apply_diff(&normalized, false);
        if self.ready && !changed.is_empty() {
            return Some(normalized);
        }
        None
    }

    fn complete(&mut self, slice: &Value, account_key: &str) -> Option<Value> {
        if self.ready || !trade_complete(slice) {
            return None;
        }
        self.ready = true;
        let snapshot = self.snapshot(account_key);
        let had_waiters = !self.pending_snapshots.is_empty();
        for reply in self.pending_snapshots.drain(..) {
            let _ = reply.send((snapshot.clone(), true));
        }
        if had_waiters { None } else { Some(snapshot) }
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
    let mut reconnect_delay = RECONNECT_DELAY;
    loop {
        state.ready = false;
        let mut ws = match TqWs::connect_url(&config.td_url, None).await {
            Ok(ws) => {
                tracing::info!(url = %config.td_url, "TQ TD connected");
                reconnect_delay = RECONNECT_DELAY;
                ws
            }
            Err(error) => {
                tracing::warn!(%error, "TQ TD connect failed");
                tokio::time::sleep(reconnect_delay).await;
                reconnect_delay = (reconnect_delay * 2).min(Duration::from_secs(30));
                continue;
            }
        };
        if send_login(&mut ws, &config).await.is_err() {
            tokio::time::sleep(reconnect_delay).await;
            reconnect_delay = (reconnect_delay * 2).min(Duration::from_secs(30));
            continue;
        }
        let mut disconnected = false;
        while !disconnected {
            tokio::select! {
                message = ws.recv_message() => {
                    match message {
                        Ok(message) => {
                            match message {
                                TqMessage::RtnData { data } => {
                                    let mut ready_snapshot = None;
                                    for slice in &data {
                                        if let Some(diff) = state.apply_slice(slice, &account_key) {
                                            hub.publish_trade_patch(&TradePatch::from_value(&diff)).await;
                                        }
                                        if let Some(snapshot) = state.complete(slice, &account_key) {
                                            ready_snapshot = Some(snapshot);
                                        }
                                    }
                                    if let Some(snapshot) = ready_snapshot {
                                        hub.publish_trade_snapshot(snapshot, true).await;
                                    }
                                }
                                TqMessage::RspLogin { code, msg } if code != 0 => {
                                    tracing::warn!(code, msg = %msg, "TQ TD login rejected");
                                    disconnected = true;
                                    continue;
                                }
                                TqMessage::RspLogin { code, msg } => {
                                    tracing::info!(code, msg = %msg, "TQ TD login successful");
                                }
                                _ => {
                                    tracing::warn!(message = ?message, "TQ TD unexpected message");
                                }
                            }
                            if ws.send_request(&TqRequest::PeekMessage).await.is_err() {
                                disconnected = true;
                            }
                        }
                        Err(error) => {
                            tracing::warn!(%error, "TQ TD frame failed");
                            disconnected = true;
                        }
                    }
                }
                command = commands.recv() => {
                    match command {
                        Some(TqTdCommand::Insert { rid, insert, reply }) => {
                            let result = send_insert(&mut ws, &config, &rid, &insert).await;
                            let failed = result.is_err();
                            let _ = reply.send(match result {
                                Ok(()) => CommandAckBody { success: true, order_id: rid, error_msg: String::new() },
                                Err(error) => CommandAckBody { success: false, order_id: rid, error_msg: error },
                            });
                            if failed {
                                disconnected = true;
                            }
                        }
                        Some(TqTdCommand::Cancel { cancel, reply }) => {
                            let result = send_cancel(&mut ws, &config, &cancel).await;
                            let failed = result.is_err();
                            let _ = reply.send(match result {
                                Ok(()) => CommandAckBody { success: true, order_id: cancel.order_id, error_msg: String::new() },
                                Err(error) => CommandAckBody { success: false, order_id: cancel.order_id, error_msg: error },
                            });
                            if failed {
                                disconnected = true;
                            }
                        }
                        Some(TqTdCommand::Snapshot { reply }) => {
                            state.pending_snapshots.retain(|sender| !sender.is_closed());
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
        tokio::time::sleep(reconnect_delay).await;
        reconnect_delay = (reconnect_delay * 2).min(Duration::from_secs(30));
    }
}

fn merge_json_objects(dst: &mut Map<String, Value>, src: &Map<String, Value>) {
    for (key, value) in src {
        match (dst.get_mut(key), value) {
            (Some(Value::Object(target)), Value::Object(source)) => {
                merge_json_objects(target, source);
            }
            _ => {
                dst.insert(key.clone(), value.clone());
            }
        }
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
        let _ = state.complete(&partial, "acct");
        assert!(!state.ready);
        assert!(state.pending_snapshots.len() == 1);
        let done = json!({
            "trade": {"acct": {"user": {"orders": {"r1": {"status": "FINISHED"}}}}},
            "trade_more_data": false
        });
        state.apply_slice(&done, "acct");
        let published = state.complete(&done, "acct");
        assert!(published.is_none());
        assert!(state.ready);
        assert!(state.pending_snapshots.is_empty());
        let (snapshot, ready) = rx.try_recv().expect("snapshot reply");
        assert!(ready);
        assert_eq!(
            snapshot["trade"]["acct"]["user"]["orders"]["r1"]["status"],
            "FINISHED"
        );
    }

    async fn recv_until(
        conn: &mut crate::tq_mock::MockTqConnection,
        mut predicate: impl FnMut(&Value) -> bool,
    ) -> Value {
        for _ in 0..16 {
            let value = tokio::time::timeout(std::time::Duration::from_secs(2), conn.recv_json())
                .await
                .expect("mock recv timeout")
                .expect("mock recv");
            if predicate(&value) {
                return value;
            }
        }
        panic!("expected TQ request not received");
    }

    async fn read_login(conn: &mut crate::tq_mock::MockTqConnection, password: &str) {
        let login = recv_until(conn, |value| value["aid"] == "req_login").await;
        assert_eq!(login["bid"], "simnow");
        assert_eq!(login["user_name"], "acct");
        assert_eq!(login["password"], password);
        recv_until(conn, |value| value["aid"] == "confirm_settlement").await;
        recv_until(conn, |value| value["aid"] == "peek_message").await;
    }

    #[tokio::test]
    async fn td_reconnects_relogs_and_resolves_pending_snapshot() {
        use crate::hub::{HubEvent, HubHandle};
        use crate::tq_mock::MockTqConnection;
        use crate::tq_ws::TestPlain;
        use tokio::net::TcpListener;
        use tokio::sync::oneshot;

        let _plain = TestPlain::enable();
        let listener = TcpListener::bind("127.0.0.1:0").await.expect("bind");
        let addr = listener.local_addr().expect("addr");
        let config = TqTdFile {
            broker_name: "simnow".to_string(),
            account_id: "acct".to_string(),
            password: "secret".to_string(),
            broker_id: String::new(),
            front_url: String::new(),
            td_url: format!("wss://127.0.0.1:{}/t/md/front/mobile", addr.port()),
        };
        let hub = HubHandle::spawn();
        let mut events = hub.subscribe();
        let handle = TqTdHandle::spawn(config, hub);
        let (closed_tx, closed_rx) = oneshot::channel();
        let (second_login_tx, second_login_rx) = oneshot::channel();
        let (snapshot_called_tx, snapshot_called_rx) = oneshot::channel();
        let (done_tx, done_rx) = oneshot::channel();

        let server = tokio::spawn(async move {
            let mut first = MockTqConnection::accept(&listener)
                .await
                .expect("first accept");
            read_login(&mut first, "secret").await;
            first
                .send_json(&json!({"aid": "rsp_login", "code": 0, "msg": "ok"}))
                .await
                .expect("login response");
            first
                .send_json(&json!({
                    "aid": "rtn_data",
                    "data": [{
                        "trade": {"leader": {"accounts": {"CNY": {
                            "currency": "CNY", "balance": 1000.0
                        }}}},
                        "trade_more_data": false
                    }]
                }))
                .await
                .expect("initial snapshot");

            let insert = recv_until(&mut first, |value| value["aid"] == "insert_order").await;
            assert_eq!(insert["user_id"], "acct");
            assert_eq!(insert["exchange_id"], "SHFE");
            assert_eq!(insert["instrument_id"], "rb2701");
            assert_eq!(insert["direction"], "BUY");
            assert_eq!(insert["offset"], "OPEN");
            assert_eq!(insert["volume"], 1);
            assert_eq!(insert["limit_price"], 3000.0);
            let cancel = recv_until(&mut first, |value| value["aid"] == "cancel_order").await;
            assert_eq!(cancel["user_id"], "acct");
            assert_eq!(cancel["order_id"], "r1");

            first
                .send_json(&json!({
                    "aid": "rtn_data",
                    "data": [{"trade": {"leader": {"user": {
                        "orders": {"r1": {"status": "FINISHED"}}
                    }}}}]
                }))
                .await
                .expect("ready trade diff");
            recv_until(&mut first, |value| value["aid"] == "peek_message").await;
            first.close().await;
            let _ = closed_tx.send(());

            let mut second = MockTqConnection::accept(&listener)
                .await
                .expect("second accept");
            read_login(&mut second, "secret").await;
            second
                .send_json(&json!({"aid": "rsp_login", "code": 0, "msg": "ok"}))
                .await
                .expect("second login response");
            let _ = second_login_tx.send(());
            let _ = tokio::time::timeout(std::time::Duration::from_secs(2), snapshot_called_rx)
                .await
                .expect("snapshot request signal");
            second
                .send_json(&json!({
                    "aid": "rtn_data",
                    "data": [{
                        "trade": {"leader": {"user": {"accounts": {"CNY": {
                            "balance": 2000.0
                        }}}}},
                        "trade_more_data": false
                    }]
                }))
                .await
                .expect("second snapshot");
            let _ = tokio::time::timeout(std::time::Duration::from_secs(2), done_rx).await;
            second.close().await;
        });

        let (initial, ready) =
            tokio::time::timeout(std::time::Duration::from_secs(2), handle.snapshot())
                .await
                .expect("initial snapshot timeout");
        assert!(ready);
        assert_eq!(
            initial["trade"]["acct"]["user"]["accounts"]["CNY"]["balance"],
            1000.0
        );

        let ack = handle
            .insert(
                "r1".to_string(),
                InsertOrderBody {
                    instrument_id: "SHFE.rb2701".to_string(),
                    exchange_id: String::new(),
                    direction: Direction::BUY,
                    offset: Offset::OPEN,
                    price_type: tqsdk_ipc::PriceType::LIMIT,
                    limit_price: Some(3000.0),
                    time_cond: tqsdk_ipc::TimeCondition::GFD,
                    volume_cond: tqsdk_ipc::VolumeCondition::ANY,
                    advanced: Default::default(),
                    offset_leg2: String::new(),
                    volume: 1,
                    min_volume: 0,
                },
            )
            .await;
        assert!(ack.success, "{}", ack.error_msg);
        let ack = handle
            .cancel(CancelOrderBody {
                order_id: "r1".to_string(),
                exchange_order_id: String::new(),
            })
            .await;
        assert!(ack.success, "{}", ack.error_msg);

        let event = tokio::time::timeout(std::time::Duration::from_secs(2), events.recv())
            .await
            .expect("trade event timeout")
            .expect("trade event");
        let HubEvent::Trade(body) = event.as_ref() else {
            panic!("expected trade event");
        };
        assert_eq!(
            body["data"]["trade"]["acct"]["user"]["orders"]["r1"]["status"],
            "FINISHED"
        );

        tokio::time::timeout(std::time::Duration::from_secs(2), closed_rx)
            .await
            .expect("closed signal")
            .expect("closed sender");
        tokio::time::timeout(std::time::Duration::from_secs(2), second_login_rx)
            .await
            .expect("second login signal")
            .expect("second login sender");

        let handle_for_snapshot = handle.clone();
        let pending = tokio::spawn(async move { handle_for_snapshot.snapshot().await });
        tokio::time::sleep(std::time::Duration::from_millis(30)).await;
        let _ = snapshot_called_tx.send(());
        let (reconnected, ready) = tokio::time::timeout(std::time::Duration::from_secs(2), pending)
            .await
            .expect("pending snapshot timeout")
            .expect("snapshot task");
        assert!(ready);
        assert_eq!(
            reconnected["trade"]["acct"]["user"]["accounts"]["CNY"]["balance"],
            2000.0
        );

        let _ = done_tx.send(());
        tokio::time::timeout(std::time::Duration::from_secs(2), server)
            .await
            .expect("server timeout")
            .expect("server task");
    }
}
