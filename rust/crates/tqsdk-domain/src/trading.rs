use std::collections::{BTreeMap, BTreeSet};

use serde_json::{Map, Value};

use crate::patch::TradePatch;
use crate::scalar::{Entity, Scalar, null, string, uint};

pub const ACCOUNT_FIELDS: &[&str] = &[
    "currency",
    "pre_balance",
    "deposit",
    "withdraw",
    "static_balance",
    "close_profit",
    "commission",
    "premium",
    "position_profit",
    "float_profit",
    "balance",
    "margin",
    "frozen_margin",
    "frozen_commission",
    "frozen_premium",
    "available",
    "risk_ratio",
];

pub const ORDER_FIELDS: &[&str] = &[
    "order_id",
    "order_type",
    "instrument_id",
    "exchange_id",
    "direction",
    "offset",
    "volume_orign",
    "volume_left",
    "trade_type",
    "price_type",
    "limit_price",
    "time_cond",
    "volume_cond",
    "advanced",
    "offset_leg2",
    "min_volume",
    "hedge_flag",
    "status",
    "last_msg",
    "insert_date_time",
    "exchange_order_id",
    "trade_price",
    "is_error",
    "is_dead",
];

pub const TRADE_FIELDS: &[&str] = &[
    "trade_id",
    "order_id",
    "exchange_id",
    "instrument_id",
    "exchange_trade_id",
    "direction",
    "offset",
    "volume",
    "price",
    "trade_date_time",
    "commission",
];

pub const POSITION_FIELDS: &[&str] = &[
    "instrument_id",
    "exchange_id",
    "volume_long_today",
    "volume_long_his",
    "volume_long",
    "volume_long_frozen_today",
    "volume_long_frozen_his",
    "volume_short_today",
    "volume_short_his",
    "volume_short",
    "volume_short_frozen_today",
    "volume_short_frozen_his",
    "order_volume_buy_open",
    "order_volume_buy_close",
    "order_volume_sell_open",
    "order_volume_sell_close",
    "open_price_long",
    "open_price_short",
    "open_cost_long",
    "open_cost_short",
    "position_price_long",
    "position_price_short",
    "position_cost_long",
    "position_cost_short",
    "last_price",
    "float_profit_long",
    "float_profit_short",
    "float_profit",
    "position_profit_long",
    "position_profit_short",
    "position_profit",
    "margin_long",
    "margin_short",
    "margin",
];

fn account_defaults() -> Entity {
    let mut defaults = vec![("currency", string("CNY"))];
    for field in ACCOUNT_FIELDS.iter().skip(1) {
        defaults.push((*field, null()));
    }
    Entity::with_defaults(&defaults)
}

fn order_defaults(id: &str) -> Entity {
    let mut defaults = Vec::new();
    for field in ORDER_FIELDS {
        let value = match *field {
            "order_id" => string(id),
            "order_type" => string("TRADE"),
            "instrument_id" | "exchange_id" | "last_msg" | "exchange_order_id" => string(""),
            "direction" => string("BUY"),
            "offset" => string("OPEN"),
            "volume_orign" | "volume_left" | "min_volume" | "insert_date_time" => uint(0),
            "trade_type" => string("STOPLOSS"),
            "price_type" => string("LIMIT"),
            "limit_price" | "trade_price" => null(),
            "time_cond" => string("GFD"),
            "volume_cond" => string("ANY"),
            "advanced" => string("NONE"),
            "offset_leg2" | "hedge_flag" => string(""),
            "status" => string("ALIVE"),
            "is_error" | "is_dead" => Scalar::Bool(false),
            _ => null(),
        };
        defaults.push((*field, value));
    }
    Entity::with_defaults(&defaults)
}

fn trade_defaults(id: &str) -> Entity {
    let mut defaults = Vec::new();
    for field in TRADE_FIELDS {
        let value = match *field {
            "trade_id" => string(id),
            "order_id" | "exchange_id" | "instrument_id" | "exchange_trade_id" => string(""),
            "direction" => string("BUY"),
            "offset" => string("OPEN"),
            "volume" | "trade_date_time" => uint(0),
            "price" | "commission" => null(),
            _ => null(),
        };
        defaults.push((*field, value));
    }
    Entity::with_defaults(&defaults)
}

fn position_defaults(id: &str) -> Entity {
    let mut defaults = Vec::new();
    for field in POSITION_FIELDS {
        let value = match *field {
            "instrument_id" => string(id),
            "exchange_id" => string(""),
            "volume_long_today"
            | "volume_long_his"
            | "volume_long"
            | "volume_long_frozen_today"
            | "volume_long_frozen_his"
            | "volume_short_today"
            | "volume_short_his"
            | "volume_short"
            | "volume_short_frozen_today"
            | "volume_short_frozen_his"
            | "order_volume_buy_open"
            | "order_volume_buy_close"
            | "order_volume_sell_open"
            | "order_volume_sell_close" => uint(0),
            _ => null(),
        };
        defaults.push((*field, value));
    }
    Entity::with_defaults(&defaults)
}

#[derive(Debug, Clone)]
pub struct TradingState {
    pub account: Entity,
    pub orders: BTreeMap<String, Entity>,
    pub trades: BTreeMap<String, Entity>,
    pub positions: BTreeMap<String, Entity>,
}

impl Default for TradingState {
    fn default() -> Self {
        Self {
            account: account_defaults(),
            orders: BTreeMap::new(),
            trades: BTreeMap::new(),
            positions: BTreeMap::new(),
        }
    }
}

impl TradingState {
    pub fn clear(&mut self) {
        self.account = account_defaults();
        self.orders.clear();
        self.trades.clear();
        self.positions.clear();
    }

    /// Apply a trade diff (`{"trade": {account: {"user": {...}}}}`).
    pub fn apply_diff(&mut self, data: &Value, reset: bool) -> BTreeSet<String> {
        if reset {
            self.clear();
        }
        let mut changed = BTreeSet::new();
        let Some(trade) = data.get("trade").and_then(Value::as_object) else {
            return changed;
        };
        for (account_id, account_payload) in trade {
            let Some(user) = account_payload.get("user").and_then(Value::as_object) else {
                continue;
            };
            if let Some(accounts) = user.get("accounts").and_then(Value::as_object) {
                for (currency, account) in accounts {
                    let Some(object) = account.as_object() else {
                        continue;
                    };
                    if !self
                        .account
                        .get("currency")
                        .is_some_and(|value| value.as_str().is_some_and(|text| !text.is_empty()))
                    {
                        self.account.insert("currency", string(currency));
                    }
                    for field in self.account.merge_patch(object) {
                        changed.insert(format!("{account_id}:account:{field}"));
                    }
                    changed.insert(format!("{account_id}:account"));
                }
            }
            if let Some(orders) = user.get("orders").and_then(Value::as_object) {
                Self::merge_entities(
                    &mut self.orders,
                    orders,
                    order_defaults,
                    "order",
                    &mut changed,
                );
            }
            if let Some(trades) = user.get("trades").and_then(Value::as_object) {
                Self::merge_entities(
                    &mut self.trades,
                    trades,
                    trade_defaults,
                    "trade",
                    &mut changed,
                );
            }
            if let Some(positions) = user.get("positions").and_then(Value::as_object) {
                Self::merge_entities(
                    &mut self.positions,
                    positions,
                    position_defaults,
                    "position",
                    &mut changed,
                );
            }
        }
        changed
    }

    /// Typed counterpart of `apply_diff`.
    pub fn apply_trade_patch(&mut self, patch: &TradePatch, reset: bool) -> BTreeSet<String> {
        self.apply_diff(&patch.to_value(), reset)
    }

    fn merge_entities(
        target: &mut BTreeMap<String, Entity>,
        patches: &Map<String, Value>,
        defaults: fn(&str) -> Entity,
        kind: &str,
        changed: &mut BTreeSet<String>,
    ) {
        for (id, patch) in patches {
            let Some(object) = patch.as_object() else {
                continue;
            };
            let entity = target.entry(id.clone()).or_insert_with(|| defaults(id));
            let changed_fields = entity.merge_patch(object);
            if !changed_fields.is_empty() {
                changed.insert(format!("{kind}:{id}"));
            }
        }
    }

    pub fn account_json(&self) -> Value {
        self.account.to_json()
    }

    pub fn orders_json(&self) -> Value {
        Value::Object(
            self.orders
                .iter()
                .map(|(id, entity)| (id.clone(), entity.to_json()))
                .collect(),
        )
    }

    pub fn trades_json(&self) -> Value {
        Value::Object(
            self.trades
                .iter()
                .map(|(id, entity)| (id.clone(), entity.to_json()))
                .collect(),
        )
    }

    pub fn positions_json(&self, hide_empty: bool) -> Value {
        let mut out = Map::new();
        for (id, entity) in &self.positions {
            if hide_empty
                && entity.get_u64("volume_long").unwrap_or(0) == 0
                && entity.get_u64("volume_short").unwrap_or(0) == 0
            {
                continue;
            }
            out.insert(id.clone(), entity.to_json());
        }
        Value::Object(out)
    }

    pub fn trading_snapshot(&self, hide_empty_positions: bool) -> Value {
        serde_json::json!({
            "account": self.account_json(),
            "orders": self.orders_json(),
            "trades": self.trades_json(),
            "positions": self.positions_json(hide_empty_positions),
        })
    }
}
