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

impl KlineBar {
    /// Parse a bar directly from a JSON object without cloning intermediate
    /// values. Returns `None` when required fields have the wrong type.
    pub fn from_value(value: &Value) -> Option<Self> {
        let object = value.as_object()?;
        let datetime = object.get("datetime")?.as_i64()?;
        let number = |key: &str| -> Option<Option<f64>> {
            match object.get(key) {
                None | Some(Value::Null) => Some(None),
                Some(Value::Number(number)) => Some(number.as_f64()),
                Some(_) => None,
            }
        };
        let integer = |key: &str| -> Option<u64> {
            match object.get(key) {
                None | Some(Value::Null) => Some(0),
                Some(Value::Number(number)) => number.as_u64().or(Some(0)),
                Some(_) => None,
            }
        };
        Some(Self {
            datetime,
            open: number("open")?,
            high: number("high")?,
            low: number("low")?,
            close: number("close")?,
            volume: integer("volume")?,
            open_oi: integer("open_oi")?,
            close_oi: integer("close_oi")?,
        })
    }
}

/// Incremental change to a kline stream.
#[derive(Debug, Clone, PartialEq)]
pub struct KlineChange {
    /// When true the client must replace its entire window with `bars`.
    pub reset: bool,
    pub bars: Vec<KlineBar>,
}

impl KlineChange {
    pub fn to_json(&self) -> Value {
        json!({"reset": self.reset, "bars": self.bars})
    }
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
        self.apply_update_change(update).is_some()
    }

    pub fn apply_update_change(&mut self, update: &Value) -> Option<KlineChange> {
        let object = update.as_object()?;
        let reset = object
            .get("reset")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let bars = object
            .get("bars")
            .and_then(Value::as_array)
            .map(|values| {
                values
                    .iter()
                    .filter_map(KlineBar::from_value)
                    .collect::<Vec<_>>()
            })
            .unwrap_or_default();
        self.apply_bars(reset, bars)
    }

    /// Incrementally merge bars into the sorted stream and return only the
    /// changed data. The common case (updating/appending the last bar) avoids
    /// cloning or sorting the whole stream.
    pub fn apply_bars(&mut self, reset: bool, bars: Vec<KlineBar>) -> Option<KlineChange> {
        if bars.is_empty() && !reset {
            return None;
        }
        if reset {
            let mut next = bars;
            next.sort_by_key(|bar| bar.datetime);
            next.dedup_by_key(|bar| bar.datetime);
            if self.bars == next {
                return None;
            }
            self.bars = next;
            return Some(KlineChange {
                reset: true,
                bars: self.bars.clone(),
            });
        }

        let old_front = self.bars.first().map(|bar| bar.datetime);
        let old_len = self.bars.len();
        let mut changed_bars = Vec::new();
        let mut prepended = false;
        for bar in bars {
            if let Some(last) = self.bars.last_mut() {
                if bar.datetime > last.datetime {
                    self.bars.push(bar.clone());
                    changed_bars.push(bar);
                    continue;
                }
                if bar.datetime == last.datetime {
                    if *last != bar {
                        *last = bar.clone();
                        changed_bars.push(bar);
                    }
                    continue;
                }
            }
            match self
                .bars
                .binary_search_by_key(&bar.datetime, |existing| existing.datetime)
            {
                Ok(index) => {
                    if self.bars[index] != bar {
                        self.bars[index] = bar.clone();
                        changed_bars.push(bar);
                    }
                }
                Err(index) => {
                    if index == 0 {
                        prepended = true;
                    }
                    self.bars.insert(index, bar.clone());
                    changed_bars.push(bar);
                }
            }
        }
        if changed_bars.is_empty() {
            return None;
        }
        let new_front = self.bars.first().map(|bar| bar.datetime);
        let needs_reset = prepended || old_front != new_front || self.bars.len() < old_len;
        if needs_reset {
            Some(KlineChange {
                reset: true,
                bars: self.bars.clone(),
            })
        } else {
            Some(KlineChange {
                reset: false,
                bars: changed_bars,
            })
        }
    }

    pub fn snapshot_json(&self) -> Value {
        json!({"bars": self.bars})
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
        object
            .get("bars")
            .and_then(Value::as_array)
            .map(|values| values.iter().filter_map(KlineBar::from_value).collect())
    }
}
