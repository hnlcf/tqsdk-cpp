use std::collections::BTreeMap;
use std::time::{SystemTime, UNIX_EPOCH};

use serde_json::{Value, json};
use tokio::sync::{mpsc, oneshot};
use tqsdk_domain::TradingState;
use tqsdk_ipc::{CancelOrderBody, CommandAckBody, Direction, InsertOrderBody, Offset, PriceType};

use crate::config::SimTdFile;
use crate::hub::HubHandle;

#[derive(Clone)]
pub struct SimTdHandle {
    tx: mpsc::Sender<TdCommand>,
}

pub enum TdCommand {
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
        reply: oneshot::Sender<Value>,
    },
    SetPrice {
        symbol: String,
        price: f64,
    },
}

impl SimTdHandle {
    pub fn spawn(config: SimTdFile, hub: HubHandle) -> Self {
        let (tx, rx) = mpsc::channel(1024);
        tokio::spawn(run_sim(rx, config, hub));
        Self { tx }
    }

    pub async fn insert(&self, rid: String, insert: InsertOrderBody) -> CommandAckBody {
        let (reply, rx) = oneshot::channel();
        if self
            .tx
            .send(TdCommand::Insert { rid, insert, reply })
            .await
            .is_err()
        {
            return CommandAckBody {
                success: false,
                order_id: String::new(),
                error_msg: "trading gateway unavailable".to_string(),
            };
        }
        rx.await.unwrap_or_else(|_| CommandAckBody {
            success: false,
            order_id: String::new(),
            error_msg: "trading gateway unavailable".to_string(),
        })
    }

    pub async fn cancel(&self, cancel: CancelOrderBody) -> CommandAckBody {
        let (reply, rx) = oneshot::channel();
        if self
            .tx
            .send(TdCommand::Cancel { cancel, reply })
            .await
            .is_err()
        {
            return CommandAckBody {
                success: false,
                order_id: String::new(),
                error_msg: "trading gateway unavailable".to_string(),
            };
        }
        rx.await.unwrap_or_else(|_| CommandAckBody {
            success: false,
            order_id: String::new(),
            error_msg: "trading gateway unavailable".to_string(),
        })
    }

    pub async fn snapshot(&self) -> (Value, bool) {
        let (reply, rx) = oneshot::channel();
        if self.tx.send(TdCommand::Snapshot { reply }).await.is_err() {
            return (json!({}), false);
        }
        rx.await
            .map(|value| (value, true))
            .unwrap_or_else(|_| (json!({}), false))
    }

    pub async fn set_price(&self, symbol: String, price: f64) {
        let _ = self.tx.send(TdCommand::SetPrice { symbol, price }).await;
    }
}

#[derive(Clone)]
pub enum TdHandle {
    Sim(SimTdHandle),
    Tq(crate::tq_td::TqTdHandle),
    Ctp(crate::ctp::CtpHandle),
}

impl TdHandle {
    pub fn sim(config: SimTdFile, hub: HubHandle) -> Self {
        Self::Sim(SimTdHandle::spawn(config, hub))
    }

    pub fn tq(config: crate::config::TqTdFile, hub: HubHandle) -> Self {
        Self::Tq(crate::tq_td::TqTdHandle::spawn(config, hub))
    }

    pub fn ctp(config: crate::config::CtpTdFile, hub: HubHandle) -> Self {
        Self::Ctp(crate::ctp::CtpHandle::spawn_td(config, hub))
    }

    pub async fn insert(&self, rid: String, insert: tqsdk_ipc::InsertOrderBody) -> CommandAckBody {
        match self {
            Self::Sim(handle) => handle.insert(rid, insert).await,
            Self::Tq(handle) => handle.insert(rid, insert).await,
            Self::Ctp(handle) => handle.insert(rid, insert).await,
        }
    }

    pub async fn cancel(&self, cancel: CancelOrderBody) -> CommandAckBody {
        match self {
            Self::Sim(handle) => handle.cancel(cancel).await,
            Self::Tq(handle) => handle.cancel(cancel).await,
            Self::Ctp(handle) => handle.cancel(cancel).await,
        }
    }

    pub async fn snapshot(&self) -> (Value, bool) {
        match self {
            Self::Sim(handle) => handle.snapshot().await,
            Self::Tq(handle) => handle.snapshot().await,
            Self::Ctp(handle) => handle.snapshot().await,
        }
    }

    pub async fn set_price(&self, symbol: String, price: f64) {
        match self {
            Self::Sim(handle) => handle.set_price(symbol, price).await,
            Self::Tq(_) | Self::Ctp(_) => {}
        }
    }

    pub async fn service(
        &self,
        rid: String,
        service: String,
        method: String,
        params: Value,
    ) -> Result<Value, String> {
        match self {
            Self::Ctp(handle) => handle.service(rid, service, method, params).await,
            Self::Sim(_) | Self::Tq(_) => Err(format!("service '{service}' is not supported")),
        }
    }

    pub(crate) async fn shutdown(&self) {
        if let Self::Ctp(handle) = self {
            handle.shutdown().await;
        }
    }
}

struct SimState {
    trading: TradingState,
    specs: BTreeMap<String, crate::config::SimSpecFile>,
    last_prices: BTreeMap<String, f64>,
    trade_seq: u64,
    hub: HubHandle,
}

async fn run_sim(mut rx: mpsc::Receiver<TdCommand>, config: SimTdFile, hub: HubHandle) {
    let mut state = SimState {
        trading: TradingState::default(),
        specs: config.specs,
        last_prices: config.last_prices,
        trade_seq: 0,
        hub: hub.clone(),
    };
    let initial = config.initial_balance;
    let account = json!({
        "currency": "CNY",
        "balance": initial,
        "pre_balance": initial,
        "available": initial,
        "margin": 0.0,
        "frozen_margin": 0.0,
        "commission": 0.0,
        "close_profit": 0.0,
        "risk_ratio": 0.0,
    });
    let _ = state.trading.apply_diff(
        &json!({"trade": {"": {"user": {"accounts": {"CNY": account}}}}}),
        false,
    );
    while let Some(command) = rx.recv().await {
        match command {
            TdCommand::Insert { rid, insert, reply } => {
                let ack = state.insert(rid, insert).await;
                let _ = reply.send(ack);
            }
            TdCommand::Cancel { cancel, reply } => {
                let ack = state.cancel(cancel).await;
                let _ = reply.send(ack);
            }
            TdCommand::Snapshot { reply } => {
                let _ = reply.send(state.snapshot());
            }
            TdCommand::SetPrice { symbol, price } => {
                state.set_price(&symbol, price).await;
            }
        }
    }
}

impl SimState {
    async fn insert(&mut self, rid: String, insert: InsertOrderBody) -> CommandAckBody {
        let Some(spec) = self.specs.get(&insert.instrument_id).cloned() else {
            return CommandAckBody {
                success: false,
                order_id: rid,
                error_msg: "unknown instrument".to_string(),
            };
        };
        if insert.volume == 0 {
            return CommandAckBody {
                success: false,
                order_id: rid,
                error_msg: "invalid volume".to_string(),
            };
        }
        let last = self.last_prices.get(&insert.instrument_id).copied();
        if insert.price_type != PriceType::LIMIT && last.is_none() {
            return CommandAckBody {
                success: false,
                order_id: rid,
                error_msg: "no market price for market order".to_string(),
            };
        }
        if insert.price_type == PriceType::LIMIT
            && insert.limit_price.is_none_or(|price| !price.is_finite())
        {
            return CommandAckBody {
                success: false,
                order_id: rid,
                error_msg: "limit order requires finite price".to_string(),
            };
        }
        let fill_price = match insert.price_type {
            PriceType::LIMIT => {
                let limit = insert.limit_price.unwrap_or(f64::NAN);
                let can_fill = match (insert.direction, last) {
                    (Direction::BUY, Some(last)) => limit >= last,
                    (Direction::SELL, Some(last)) => limit <= last,
                    _ => false,
                };
                if can_fill { last } else { None }
            }
            _ => last,
        };
        let insert_time = unix_nanos();
        let mut order = order_json(&rid, &insert, insert_time);
        let mut user = serde_json::Map::new();
        let mut filled_trade = None;
        let mut position_patch = None;
        if let Some(price) = fill_price {
            order["status"] = json!("FINISHED");
            order["is_dead"] = json!(true);
            order["is_error"] = json!(false);
            order["last_msg"] = json!("全部成交");
            order["volume_left"] = json!(0);
            order["trade_price"] = json!(price);
            let trade_id = format!("trade_{}", self.trade_seq);
            self.trade_seq = self.trade_seq.saturating_add(1);
            let trade = json!({
                "trade_id": trade_id,
                "order_id": rid,
                "instrument_id": insert.instrument_id,
                "direction": insert.direction,
                "offset": insert.offset,
                "price": price,
                "volume": insert.volume,
                "trade_date_time": insert_time,
                "commission": 0.0,
            });
            position_patch = Some(self.fill_position(&insert, price, &spec));
            filled_trade = Some((trade_id, trade));
        } else {
            order["status"] = json!("ALIVE");
            order["is_dead"] = json!(false);
            order["is_error"] = json!(false);
            order["last_msg"] = json!("已报");
            order["volume_left"] = json!(insert.volume);
        }
        user.insert("orders".to_string(), json!({rid.clone(): order}));
        if let Some((trade_id, trade)) = filled_trade {
            user.insert("trades".to_string(), json!({trade_id: trade}));
        }
        if let Some(position) = position_patch {
            user.insert(
                "positions".to_string(),
                json!({insert.instrument_id.clone(): position}),
            );
        }
        let diff = json!({"trade": {"": {"user": user}}});
        let _ = self.trading.apply_diff(&diff, false);
        self.hub.publish_trade(diff).await;
        if fill_price.is_some() {
            let account = self.recalculate_account(&spec);
            let account_diff = json!({"trade": {"": {"user": {"accounts": {"CNY": account}}}}});
            let _ = self.trading.apply_diff(&account_diff, false);
            self.hub.publish_trade(account_diff).await;
        }
        CommandAckBody {
            success: true,
            order_id: rid,
            error_msg: String::new(),
        }
    }

    async fn cancel(&mut self, cancel: CancelOrderBody) -> CommandAckBody {
        let order = self.trading.orders.get(&cancel.order_id);
        let Some(order) = order else {
            return CommandAckBody {
                success: false,
                order_id: cancel.order_id,
                error_msg: "order not found".to_string(),
            };
        };
        if order.get_str("status") != Some("ALIVE") {
            return CommandAckBody {
                success: false,
                order_id: cancel.order_id,
                error_msg: "order is not alive".to_string(),
            };
        }
        let patch = json!({
            "status": "FINISHED",
            "is_dead": true,
            "last_msg": "已撤销",
        });
        let diff = json!({"trade": {"": {"user": {"orders": {cancel.order_id.clone(): patch}}}}
        });
        let _ = self.trading.apply_diff(&diff, false);
        self.hub.publish_trade(diff).await;
        CommandAckBody {
            success: true,
            order_id: cancel.order_id,
            error_msg: String::new(),
        }
    }

    fn fill_position(
        &mut self,
        insert: &InsertOrderBody,
        price: f64,
        spec: &crate::config::SimSpecFile,
    ) -> Value {
        let existing = self
            .trading
            .positions
            .get(&insert.instrument_id)
            .cloned()
            .unwrap_or_default();
        let mut long = existing.get_u64("volume_long").unwrap_or(0);
        let mut short = existing.get_u64("volume_short").unwrap_or(0);
        let mut open_long = existing.get_f64("open_price_long").unwrap_or(f64::NAN);
        let mut open_short = existing.get_f64("open_price_short").unwrap_or(f64::NAN);
        match insert.offset {
            Offset::OPEN if insert.direction == Direction::BUY => {
                let total = long.saturating_add(insert.volume);
                open_long = if long == 0 || !open_long.is_finite() {
                    price
                } else {
                    (open_long * long as f64 + price * insert.volume as f64) / total as f64
                };
                long = total;
            }
            Offset::OPEN => {
                let total = short.saturating_add(insert.volume);
                open_short = if short == 0 || !open_short.is_finite() {
                    price
                } else {
                    (open_short * short as f64 + price * insert.volume as f64) / total as f64
                };
                short = total;
            }
            _ if insert.direction == Direction::SELL => {
                long = long.saturating_sub(insert.volume);
            }
            _ => {
                short = short.saturating_sub(insert.volume);
            }
        }
        if long == 0 {
            open_long = f64::NAN;
        }
        if short == 0 {
            open_short = f64::NAN;
        }
        let margin_long = long as f64 * price * spec.volume_multiple * spec.margin_rate;
        let margin_short = short as f64 * price * spec.volume_multiple * spec.margin_rate;
        let margin = margin_long + margin_short;
        json!({
            "instrument_id": insert.instrument_id,
            "volume_long_today": long,
            "volume_long_his": 0,
            "volume_long": long,
            "volume_long_frozen_today": 0,
            "volume_long_frozen_his": 0,
            "volume_short_today": short,
            "volume_short_his": 0,
            "volume_short": short,
            "volume_short_frozen_today": 0,
            "volume_short_frozen_his": 0,
            "open_price_long": if open_long.is_finite() { json!(open_long) } else { Value::Null },
            "open_price_short": if open_short.is_finite() { json!(open_short) } else { Value::Null },
            "position_price_long": if open_long.is_finite() { json!(open_long) } else { Value::Null },
            "position_price_short": if open_short.is_finite() { json!(open_short) } else { Value::Null },
            "last_price": price,
            "margin": margin,
            "margin_long": margin_long,
            "margin_short": margin_short,
            "float_profit": 0.0,
            "float_profit_long": 0.0,
            "float_profit_short": 0.0,
        })
    }

    fn recalculate_account(&mut self, _spec: &crate::config::SimSpecFile) -> Value {
        let account = self.trading.account_json();
        let balance = account
            .get("balance")
            .and_then(Value::as_f64)
            .unwrap_or(0.0);
        let margin: f64 = self
            .trading
            .positions
            .values()
            .filter_map(|position| position.get_f64("margin"))
            .sum();
        let available = balance - margin;
        json!({
            "balance": balance,
            "available": available,
            "margin": margin,
            "frozen_margin": 0.0,
            "risk_ratio": if balance > 0.0 { 1.0 - available / balance } else { 0.0 },
        })
    }

    async fn set_price(&mut self, symbol: &str, price: f64) {
        self.last_prices.insert(symbol.to_string(), price);
    }

    fn snapshot(&self) -> Value {
        let account = self.trading.account_json();
        json!({
            "trade": {
                "": {
                    "user": {
                        "accounts": {"CNY": account},
                        "orders": self.trading.orders_json(),
                        "trades": self.trading.trades_json(),
                        "positions": self.trading.positions_json(false),
                    }
                }
            }
        })
    }
}

fn order_json(rid: &str, insert: &InsertOrderBody, insert_time: u64) -> Value {
    json!({
        "order_id": rid,
        "instrument_id": insert.instrument_id,
        "direction": insert.direction,
        "offset": insert.offset,
        "volume_orign": insert.volume,
        "volume_left": insert.volume,
        "status": "ALIVE",
        "is_dead": false,
        "last_msg": "",
        "insert_date_time": insert_time,
    })
}

fn unix_nanos() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_nanos().min(u128::from(u64::MAX)) as u64)
        .unwrap_or(0)
}
