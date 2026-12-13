use std::collections::BTreeMap;

use serde_json::{Map, Value, json};

use crate::kline::KlineStream;
use crate::patch::MarketDataPatch;
use crate::quote::Quote;
use crate::tick::TickSeries;
use crate::trading::TradingState;

#[derive(Debug, Clone, Default)]
pub struct MarketDelta {
    pub quotes: BTreeMap<String, Quote>,
    pub klines: BTreeMap<(String, i64), KlineStream>,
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

    /// Apply a MarketDataPush `data` object and return the changed entities
    /// for downstream actor/WS fanout. Only changed entities are cloned.
    pub fn apply_market_data_delta(&mut self, data: &Value) -> MarketDelta {
        let mut delta = MarketDelta::default();
        let Some(object) = data.as_object() else {
            return delta;
        };
        if let Some(quotes) = object.get("quotes").and_then(Value::as_object) {
            for (symbol, patch) in quotes {
                let Some(patch) = patch.as_object() else {
                    continue;
                };
                let changed = {
                    let quote = self.ensure_quote(symbol);
                    !quote.merge_patch(patch).is_empty()
                };
                if changed && let Some(quote) = self.quotes.get(symbol) {
                    delta.quotes.insert(symbol.clone(), quote.clone());
                }
                if let (Some(series), Some(quote)) =
                    (self.ticks.get_mut(symbol), self.quotes.get(symbol))
                {
                    let _ = series.append_quote(quote);
                }
            }
        }
        if let Some(klines) = object.get("klines").and_then(Value::as_object) {
            for (symbol, durations) in klines {
                let Some(durations) = durations.as_object() else {
                    continue;
                };
                for (duration_text, update) in durations {
                    let Ok(duration_ns) = duration_text.parse::<i64>() else {
                        continue;
                    };
                    if self.ensure_kline(symbol, duration_ns).apply_update(update)
                        && let Some(stream) = self.klines.get(&(symbol.clone(), duration_ns))
                    {
                        delta
                            .klines
                            .insert((symbol.clone(), duration_ns), stream.clone());
                    }
                }
            }
        }
        delta
    }

    pub fn apply_market_data(&mut self, data: &Value) -> bool {
        !self.apply_market_data_delta(data).is_empty()
    }

    /// Typed counterpart of `apply_market_data_delta`.
    pub fn apply_market_patch(&mut self, patch: &MarketDataPatch) -> MarketDelta {
        self.apply_market_data_delta(&patch.to_value())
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
