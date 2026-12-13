use serde::{Deserialize, Serialize};
use serde_json::{Map, Value, json};

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct KlineBar {
    pub datetime: i64,
    #[serde(default)]
    pub open: Option<f64>,
    #[serde(default)]
    pub high: Option<f64>,
    #[serde(default)]
    pub low: Option<f64>,
    #[serde(default)]
    pub close: Option<f64>,
    #[serde(default)]
    pub volume: u64,
    #[serde(default)]
    pub open_oi: u64,
    #[serde(default)]
    pub close_oi: u64,
}

#[derive(Debug, Clone, PartialEq)]
pub struct KlineStream {
    pub symbol: String,
    pub duration_ns: i64,
    pub bars: Vec<KlineBar>,
}

impl KlineStream {
    pub fn new(symbol: impl Into<String>, duration_ns: i64) -> Self {
        Self {
            symbol: symbol.into(),
            duration_ns,
            bars: Vec::new(),
        }
    }

    /// Apply `{reset, bars}` from a MarketDataPush Kline frame.
    pub fn apply_update(&mut self, update: &Value) -> bool {
        let Some(object) = update.as_object() else {
            return false;
        };
        let reset = object
            .get("reset")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let bars: Vec<KlineBar> = object
            .get("bars")
            .and_then(Value::as_array)
            .map(|values| {
                values
                    .iter()
                    .filter_map(|value| serde_json::from_value(value.clone()).ok())
                    .collect()
            })
            .unwrap_or_default();
        if bars.is_empty() && !reset {
            return false;
        }
        let before = self.bars.clone();
        if reset {
            self.bars = bars;
        } else {
            for bar in bars {
                match self
                    .bars
                    .binary_search_by_key(&bar.datetime, |existing| existing.datetime)
                {
                    Ok(index) => self.bars[index] = bar,
                    Err(index) => self.bars.insert(index, bar),
                }
            }
        }
        self.bars.sort_by_key(|bar| bar.datetime);
        self.bars.dedup_by_key(|bar| bar.datetime);
        before != self.bars
    }

    pub fn snapshot_json(&self) -> Value {
        json!({
            "bars": self.bars,
        })
    }

    pub fn diff_json(&self, reset: bool) -> Value {
        if reset {
            json!({"reset": true, "bars": self.bars})
        } else {
            let last = self.bars.last().cloned();
            json!({"reset": false, "bars": last.into_iter().collect::<Vec<_>>()})
        }
    }

    pub fn bars_json(object: &Map<String, Value>) -> Option<Vec<KlineBar>> {
        object.get("bars").and_then(Value::as_array).map(|values| {
            values
                .iter()
                .filter_map(|value| serde_json::from_value(value.clone()).ok())
                .collect()
        })
    }
}
