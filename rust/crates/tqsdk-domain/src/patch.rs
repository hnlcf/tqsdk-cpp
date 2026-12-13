//! Typed patches at the protocol boundary.
//!
//! Field names remain strings because the public wire schema is open, but
//! values are `Scalar`/`KlineBar`, never `serde_json::Value`, inside adapters
//! and state merging.

use std::collections::BTreeMap;

use serde_json::{Map, Value, json};

use crate::kline::KlineBar;
use crate::scalar::Scalar;

#[derive(Debug, Clone, Default, PartialEq)]
pub struct MarketDataPatch {
    pub quotes: BTreeMap<String, QuotePatch>,
    pub klines: BTreeMap<(String, i64), KlinePatch>,
}

#[derive(Debug, Clone, Default, PartialEq)]
pub struct QuotePatch {
    pub fields: BTreeMap<String, Scalar>,
}

#[derive(Debug, Clone, Default, PartialEq)]
pub struct KlinePatch {
    pub reset: bool,
    pub bars: Vec<KlineBar>,
}

impl MarketDataPatch {
    pub fn from_value(value: &Value) -> Self {
        let mut patch = Self::default();
        let Some(object) = value.as_object() else {
            return patch;
        };
        if let Some(quotes) = object.get("quotes").and_then(Value::as_object) {
            for (symbol, fields) in quotes {
                let Some(fields) = fields.as_object() else {
                    continue;
                };
                patch.quotes.insert(
                    symbol.clone(),
                    QuotePatch {
                        fields: fields
                            .iter()
                            .filter_map(|(key, value)| {
                                Scalar::from_json(value).map(|value| (key.clone(), value))
                            })
                            .collect(),
                    },
                );
            }
        }
        if let Some(klines) = object.get("klines").and_then(Value::as_object) {
            for (symbol, durations) in klines {
                let Some(durations) = durations.as_object() else {
                    continue;
                };
                for (duration, update) in durations {
                    let Ok(duration_ns) = duration.parse::<i64>() else {
                        continue;
                    };
                    let Some(update) = update.as_object() else {
                        continue;
                    };
                    let reset = update
                        .get("reset")
                        .and_then(Value::as_bool)
                        .unwrap_or(false);
                    let bars = update
                        .get("bars")
                        .and_then(Value::as_array)
                        .map(|bars| {
                            bars.iter()
                                .filter_map(|bar| serde_json::from_value(bar.clone()).ok())
                                .collect()
                        })
                        .unwrap_or_default();
                    patch
                        .klines
                        .insert((symbol.clone(), duration_ns), KlinePatch { reset, bars });
                }
            }
        }
        patch
    }

    pub fn to_value(&self) -> Value {
        let mut out = Map::new();
        if !self.quotes.is_empty() {
            let mut quotes = Map::new();
            for (symbol, patch) in &self.quotes {
                quotes.insert(symbol.clone(), patch.to_value());
            }
            out.insert("quotes".to_string(), Value::Object(quotes));
        }
        if !self.klines.is_empty() {
            let mut klines = Map::new();
            for ((symbol, duration), patch) in &self.klines {
                let per_symbol = klines
                    .entry(symbol.clone())
                    .or_insert_with(|| Value::Object(Map::new()));
                if let Value::Object(per_symbol) = per_symbol {
                    per_symbol.insert(
                        duration.to_string(),
                        json!({"reset": patch.reset, "bars": patch.bars}),
                    );
                }
            }
            out.insert("klines".to_string(), Value::Object(klines));
        }
        Value::Object(out)
    }

    pub fn is_empty(&self) -> bool {
        self.quotes.is_empty() && self.klines.is_empty()
    }
}

impl QuotePatch {
    pub fn to_value(&self) -> Value {
        Value::Object(
            self.fields
                .iter()
                .map(|(key, value)| (key.clone(), value.to_json()))
                .collect(),
        )
    }
}

#[derive(Debug, Clone, Default, PartialEq)]
pub struct TradePatch {
    /// account id -> user payload
    pub accounts: BTreeMap<String, UserPatch>,
}

#[derive(Debug, Clone, Default, PartialEq)]
pub struct UserPatch {
    pub accounts: BTreeMap<String, FieldPatch>,
    pub orders: BTreeMap<String, FieldPatch>,
    pub trades: BTreeMap<String, FieldPatch>,
    pub positions: BTreeMap<String, FieldPatch>,
}

#[derive(Debug, Clone, Default, PartialEq)]
pub struct FieldPatch {
    pub fields: BTreeMap<String, Scalar>,
}

impl TradePatch {
    pub fn from_value(value: &Value) -> Self {
        let mut patch = Self::default();
        let Some(trade) = value.get("trade").and_then(Value::as_object) else {
            return patch;
        };
        for (account_id, payload) in trade {
            let Some(user) = payload.get("user").and_then(Value::as_object) else {
                continue;
            };
            let mut user_patch = UserPatch::default();
            for (kind, target) in [
                ("accounts", &mut user_patch.accounts),
                ("orders", &mut user_patch.orders),
                ("trades", &mut user_patch.trades),
                ("positions", &mut user_patch.positions),
            ] {
                let Some(items) = user.get(kind).and_then(Value::as_object) else {
                    continue;
                };
                for (id, fields) in items {
                    let Some(fields) = fields.as_object() else {
                        continue;
                    };
                    target.insert(
                        id.clone(),
                        FieldPatch {
                            fields: fields
                                .iter()
                                .filter_map(|(key, value)| {
                                    Scalar::from_json(value).map(|value| (key.clone(), value))
                                })
                                .collect(),
                        },
                    );
                }
            }
            patch.accounts.insert(account_id.clone(), user_patch);
        }
        patch
    }

    pub fn to_value(&self) -> Value {
        let mut trade = Map::new();
        for (account_id, user) in &self.accounts {
            trade.insert(
                account_id.clone(),
                json!({"user": {
                    "accounts": fields_map(&user.accounts),
                    "orders": fields_map(&user.orders),
                    "trades": fields_map(&user.trades),
                    "positions": fields_map(&user.positions),
                }}),
            );
        }
        json!({"trade": Value::Object(trade)})
    }

    pub fn is_empty(&self) -> bool {
        self.accounts.is_empty()
    }
}

fn fields_map(items: &BTreeMap<String, FieldPatch>) -> Value {
    Value::Object(
        items
            .iter()
            .map(|(id, patch)| {
                (
                    id.clone(),
                    Value::Object(
                        patch
                            .fields
                            .iter()
                            .map(|(key, value)| (key.clone(), value.to_json()))
                            .collect(),
                    ),
                )
            })
            .collect(),
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn market_patch_roundtrips_quote_and_kline() {
        let value = json!({
            "quotes": {"SHFE.rb2701": {"last_price": 3800.0, "volume": 42}},
            "klines": {"SHFE.rb2701": {"60000000000": {
                "reset": true,
                "bars": [{"datetime": 1, "open": 1.0, "close": 2.0, "volume": 3}]
            }}}
        });
        let patch = MarketDataPatch::from_value(&value);
        assert_eq!(
            patch.quotes["SHFE.rb2701"].fields["last_price"],
            Scalar::Float(3800.0)
        );
        assert_eq!(
            patch.klines[&("SHFE.rb2701".to_string(), 60_000_000_000)]
                .bars
                .len(),
            1
        );
        assert_eq!(patch.to_value()["quotes"]["SHFE.rb2701"]["volume"], 42);
    }

    #[test]
    fn trade_patch_roundtrips_accounts() {
        let value = json!({"trade": {"": {"user": {"accounts": {"CNY": {
            "currency": "CNY", "balance": 1000000.0
        }}}}}});
        let patch = TradePatch::from_value(&value);
        assert_eq!(
            patch.accounts[""].accounts["CNY"].fields["balance"],
            Scalar::Float(1000000.0)
        );
        assert_eq!(
            patch.to_value()["trade"][""]["user"]["accounts"]["CNY"]["currency"],
            "CNY"
        );
    }

    #[test]
    fn trade_patch_roundtrips_entities() {
        let value = json!({"trade": {"acc": {"user": {"orders": {"oid": {
            "status": "ALIVE", "volume_left": 1
        }}}}}});
        let patch = TradePatch::from_value(&value);
        assert_eq!(
            patch.accounts["acc"].orders["oid"].fields["status"],
            Scalar::String("ALIVE".into())
        );
        assert_eq!(
            patch.to_value()["trade"]["acc"]["user"]["orders"]["oid"]["volume_left"],
            1
        );
    }
}
