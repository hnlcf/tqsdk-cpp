use std::collections::VecDeque;

use serde::{Deserialize, Serialize};
use serde_json::Value;

use crate::quote::Quote;

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Tick {
    pub instrument_id: String,
    pub datetime: String,
    #[serde(default)]
    pub last_price: Option<f64>,
    #[serde(default)]
    pub highest: Option<f64>,
    #[serde(default)]
    pub lowest: Option<f64>,
    #[serde(default)]
    pub open: Option<f64>,
    #[serde(default)]
    pub close: Option<f64>,
    #[serde(default)]
    pub pre_close: Option<f64>,
    #[serde(default)]
    pub pre_settlement: Option<f64>,
    #[serde(default)]
    pub average: Option<f64>,
    #[serde(default)]
    pub turnover: Option<f64>,
    #[serde(default)]
    pub open_interest: Option<f64>,
    #[serde(default)]
    pub volume: u64,
    #[serde(default)]
    pub bid_price: [Option<f64>; 5],
    #[serde(default)]
    pub ask_price: [Option<f64>; 5],
    #[serde(default)]
    pub bid_volume: [u64; 5],
    #[serde(default)]
    pub ask_volume: [u64; 5],
}

impl Tick {
    pub fn from_quote(quote: &Quote) -> Self {
        let mut bid_price = [None; 5];
        let mut ask_price = [None; 5];
        let mut bid_volume = [0u64; 5];
        let mut ask_volume = [0u64; 5];
        const BID_PRICE: [&str; 5] = [
            "bid_price1",
            "bid_price2",
            "bid_price3",
            "bid_price4",
            "bid_price5",
        ];
        const ASK_PRICE: [&str; 5] = [
            "ask_price1",
            "ask_price2",
            "ask_price3",
            "ask_price4",
            "ask_price5",
        ];
        const BID_VOLUME: [&str; 5] = [
            "bid_volume1",
            "bid_volume2",
            "bid_volume3",
            "bid_volume4",
            "bid_volume5",
        ];
        const ASK_VOLUME: [&str; 5] = [
            "ask_volume1",
            "ask_volume2",
            "ask_volume3",
            "ask_volume4",
            "ask_volume5",
        ];
        for index in 0..5 {
            bid_price[index] = quote.f64(BID_PRICE[index]);
            ask_price[index] = quote.f64(ASK_PRICE[index]);
            bid_volume[index] = quote.u64(BID_VOLUME[index]);
            ask_volume[index] = quote.u64(ASK_VOLUME[index]);
        }
        Self {
            instrument_id: quote.instrument_id.clone(),
            datetime: quote.text("datetime").to_string(),
            last_price: quote.f64("last_price"),
            highest: quote.f64("highest"),
            lowest: quote.f64("lowest"),
            open: quote.f64("open"),
            close: quote.f64("close"),
            pre_close: quote.f64("pre_close"),
            pre_settlement: quote.f64("pre_settlement"),
            average: quote.f64("average"),
            turnover: quote.f64("turnover"),
            open_interest: quote.f64("open_interest"),
            volume: quote.u64("volume"),
            bid_price,
            ask_price,
            bid_volume,
            ask_volume,
        }
    }

    pub fn to_json(&self) -> Value {
        serde_json::to_value(self).unwrap_or(Value::Null)
    }
}

#[derive(Debug, Clone, PartialEq)]
struct TickKey {
    datetime: String,
    last_price: Option<f64>,
    bid1: Option<f64>,
    ask1: Option<f64>,
    volume: u64,
}

#[derive(Debug, Clone)]
pub struct TickSeries {
    capacity: usize,
    pub data: VecDeque<Tick>,
    last: Option<TickKey>,
}

impl TickSeries {
    pub fn new(capacity: usize) -> Self {
        Self {
            capacity: capacity.max(1),
            data: VecDeque::new(),
            last: None,
        }
    }

    pub fn append_quote(&mut self, quote: &Quote) -> bool {
        let Some(last_price) = quote.f64("last_price") else {
            return false;
        };
        let key = TickKey {
            datetime: quote.text("datetime").to_string(),
            last_price: Some(last_price),
            bid1: quote.f64("bid_price1"),
            ask1: quote.f64("ask_price1"),
            volume: quote.u64("volume"),
        };
        if self.last.as_ref() == Some(&key) {
            return false;
        }
        self.data.push_back(Tick::from_quote(quote));
        while self.data.len() > self.capacity {
            self.data.pop_front();
        }
        self.last = Some(key);
        true
    }
}
