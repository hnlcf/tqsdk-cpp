use std::collections::BTreeMap;

use serde_json::{Map, Value, json};

use crate::kline::{KlineChange, KlineStream};
use crate::patch::MarketDataPatch;
use crate::quote::Quote;
use crate::scalar::Scalar;
use crate::tick::TickSeries;
use crate::trading::TradingState;

/// Changed quote fields for one symbol. Only fields whose values changed are
/// stored, avoiding cloning and re-serializing the full 48-field quote.
#[derive(Debug, Clone, Default, PartialEq)]
pub struct QuoteChange {
    pub fields: BTreeMap<String, Scalar>,
}

impl QuoteChange {
    pub fn to_json(&self) -> Value {
        let mut out = Map::new();
        for (key, value) in &self.fields {
            out.insert(key.clone(), value.to_json());
        }
        Value::Object(out)
    }
}

#[derive(Debug, Clone, Default)]
pub struct MarketDelta {
    pub quotes: BTreeMap<String, QuoteChange>,
    pub klines: BTreeMap<(String, i64), KlineChange>,
}

impl MarketDelta {
    pub fn is_empty(&self) -> bool {
        self.quotes.is_empty() && self.klines.is_empty()
    }
}

#[derive(Debug, Default)]
pub struct MarketState {
    pub quotes: BTreeMap<String, Quote>,
    pub klines: BTreeMap<(String, i64), KlineStream>,
    pub ticks: BTreeMap<String, TickSeries>,
    pub trading: TradingState,
}

impl MarketState {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn ensure_quote(&mut self, symbol: &str) -> &mut Quote {
        self.quotes
            .entry(symbol.to_string())
            .or_insert_with(|| Quote::placeholder(symbol))
    }

    pub fn ensure_tick_series(&mut self, symbol: &str, capacity: usize) -> &mut TickSeries {
        self.ticks
            .entry(symbol.to_string())
            .or_insert_with(|| TickSeries::new(capacity))
    }

    pub fn ensure_kline(&mut self, symbol: &str, duration_ns: i64) -> &mut KlineStream {
        self.klines
            .entry((symbol.to_string(), duration_ns))
            .or_insert_with(|| KlineStream::new(symbol, duration_ns))
    }

    /// Apply `MarketDataPush.data` through the typed patch path and return a
    /// lightweight changed-field delta for downstream fanout.
    pub fn apply_market_data_delta(&mut self, data: &Value) -> MarketDelta {
        self.apply_market_patch(&MarketDataPatch::from_value(data))
    }

    pub fn apply_market_data(&mut self, data: &Value) -> bool {
        !self.apply_market_data_delta(data).is_empty()
    }

    /// Direct typed merge. No JSON round-trip and no full entity clones.
    pub fn apply_market_patch(&mut self, patch: &MarketDataPatch) -> MarketDelta {
        let mut delta = MarketDelta::default();
        for (symbol, quote_patch) in &patch.quotes {
            let changed = {
                let quote = self.ensure_quote(symbol);
                quote.apply_patch(quote_patch)
            };
            if !changed.is_empty()
                && let Some(quote) = self.quotes.get(symbol)
            {
                let mut fields = BTreeMap::new();
                for field in changed {
                    if let Some(scalar) = quote.data.get(&field) {
                        fields.insert(field, scalar.clone());
                    }
                }
                if !fields.is_empty() {
                    delta.quotes.insert(symbol.clone(), QuoteChange { fields });
                }
            }
            if let (Some(series), Some(quote)) =
                (self.ticks.get_mut(symbol), self.quotes.get(symbol))
            {
                let _ = series.append_quote(quote);
            }
        }
        for ((symbol, duration_ns), kline_patch) in &patch.klines {
            let change = {
                let stream = self.ensure_kline(symbol, *duration_ns);
                stream.apply_bars(kline_patch.reset, kline_patch.bars.clone())
            };
            if let Some(change) = change {
                delta.klines.insert((symbol.clone(), *duration_ns), change);
            }
        }
        delta
    }

    pub fn apply_trade_data(&mut self, data: &Value, reset: bool) -> bool {
        let reset = reset || data.get("reset").and_then(Value::as_bool).unwrap_or(false);
        !self.trading.apply_diff(data, reset).is_empty()
    }

    pub fn quote_json(&self, symbol: &str) -> Option<Value> {
        self.quotes.get(symbol).map(Quote::full_json)
    }

    pub fn quotes_json(&self, symbols: &[String]) -> Value {
        let mut out = Map::new();
        for symbol in symbols {
            if let Some(quote) = self.quotes.get(symbol) {
                out.insert(symbol.clone(), quote.full_json());
            }
        }
        Value::Object(out)
    }

    pub fn kline_json(&self, symbol: &str, duration_ns: i64, limit: usize) -> Value {
        let bars = self
            .klines
            .get(&(symbol.to_string(), duration_ns))
            .map(|stream| {
                let start = stream.bars.len().saturating_sub(limit);
                stream.bars[start..].to_vec()
            })
            .unwrap_or_default();
        let has_more = false;
        json!({
            "symbol": symbol,
            "duration_ns": duration_ns,
            "bars": bars,
            "has_more": has_more,
            "source": "stream",
            "limit": limit,
        })
    }

    pub fn kline_snapshot(&self, symbol: &str, duration_ns: i64) -> Value {
        self.klines
            .get(&(symbol.to_string(), duration_ns))
            .map(KlineStream::snapshot_json)
            .unwrap_or_else(|| json!({"bars": []}))
    }

    pub fn tick_json(&self, symbol: &str, limit: usize) -> Vec<Value> {
        self.ticks
            .get(symbol)
            .map(|series| {
                let start = series.data.len().saturating_sub(limit);
                series
                    .data
                    .iter()
                    .skip(start)
                    .map(|tick| tick.to_json())
                    .collect()
            })
            .unwrap_or_default()
    }
}
