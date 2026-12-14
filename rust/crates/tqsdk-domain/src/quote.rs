use std::collections::BTreeSet;

use serde_json::{Map, Value};

use crate::scalar::{Entity, Scalar, null, string, uint};

/// Full quote fields emitted by `quote_to_json()` in the C++ baseline.
pub const QUOTE_FIELDS: &[&str] = &[
    "datetime",
    "volume_multiple",
    "price_tick",
    "price_decs",
    "max_market_order_volume",
    "min_market_order_volume",
    "max_limit_order_volume",
    "min_limit_order_volume",
    "margin",
    "commission",
    "last_price",
    "pre_settlement",
    "pre_close",
    "pre_open_interest",
    "open",
    "highest",
    "lowest",
    "volume",
    "turnover",
    "open_interest",
    "close",
    "average",
    "settlement",
    "upper_limit",
    "lower_limit",
    "bid_price1",
    "ask_price1",
    "bid_price2",
    "ask_price2",
    "bid_price3",
    "ask_price3",
    "bid_price4",
    "ask_price4",
    "bid_price5",
    "ask_price5",
    "bid_volume1",
    "ask_volume1",
    "bid_volume2",
    "ask_volume2",
    "bid_volume3",
    "ask_volume3",
    "bid_volume4",
    "ask_volume4",
    "bid_volume5",
    "ask_volume5",
];

const QUOTE_UINT_FIELDS: &[&str] = &[
    "volume_multiple",
    "price_decs",
    "max_market_order_volume",
    "min_market_order_volume",
    "max_limit_order_volume",
    "min_limit_order_volume",
    "volume",
    "bid_volume1",
    "ask_volume1",
    "bid_volume2",
    "ask_volume2",
    "bid_volume3",
    "ask_volume3",
    "bid_volume4",
    "ask_volume4",
    "bid_volume5",
    "ask_volume5",
];

const QUOTE_FLOAT_FIELDS: &[&str] = &[
    "price_tick",
    "margin",
    "commission",
    "last_price",
    "pre_settlement",
    "pre_close",
    "pre_open_interest",
    "open",
    "highest",
    "lowest",
    "turnover",
    "open_interest",
    "close",
    "average",
    "settlement",
    "upper_limit",
    "lower_limit",
    "bid_price1",
    "ask_price1",
    "bid_price2",
    "ask_price2",
    "bid_price3",
    "ask_price3",
    "bid_price4",
    "ask_price4",
    "bid_price5",
    "ask_price5",
];

#[derive(Debug, Clone, PartialEq)]
pub struct Quote {
    pub instrument_id: String,
    pub data: Entity,
}

impl Quote {
    pub fn placeholder(instrument_id: impl Into<String>) -> Self {
        let mut defaults: Vec<(&str, Scalar)> = Vec::with_capacity(QUOTE_FIELDS.len());
        defaults.push(("datetime", string("")));
        for field in QUOTE_UINT_FIELDS {
            defaults.push((field, uint(0)));
        }
        for field in QUOTE_FLOAT_FIELDS {
            defaults.push((field, null()));
        }
        Self {
            instrument_id: instrument_id.into(),
            data: Entity::with_defaults(&defaults),
        }
    }

    pub fn merge_patch(&mut self, patch: &Map<String, Value>) -> BTreeSet<String> {
        if let Some(value) = patch.get("instrument_id").and_then(Value::as_str)
            && !value.is_empty()
        {
            self.instrument_id = value.to_string();
        }
        self.data.merge_patch(patch)
    }

    /// Apply a typed quote patch directly without JSON round-tripping.
    pub fn apply_patch(&mut self, patch: &crate::patch::QuotePatch) -> BTreeSet<String> {
        if let Some(crate::scalar::Scalar::String(value)) = patch.fields.get("instrument_id")
            && !value.is_empty()
        {
            self.instrument_id = value.clone();
        }
        self.data.merge_scalars(&patch.fields)
    }

    pub fn full_json(&self) -> Value {
        let mut out = Map::new();
        out.insert(
            "instrument_id".to_string(),
            Value::String(self.instrument_id.clone()),
        );
        for field in QUOTE_FIELDS {
            let value = self
                .data
                .get(field)
                .map(Scalar::to_json)
                .unwrap_or(Value::Null);
            out.insert((*field).to_string(), value);
        }
        Value::Object(out)
    }

    pub fn f64(&self, field: &str) -> Option<f64> {
        self.data.get_f64(field)
    }

    pub fn u64(&self, field: &str) -> u64 {
        self.data.get_u64(field).unwrap_or(0)
    }

    pub fn text(&self, field: &str) -> &str {
        self.data.get_str(field).unwrap_or("")
    }
}
