use std::collections::BTreeMap;
use std::time::Duration;

use serde_json::{Map, Value, json};
use tokio::sync::mpsc;

use crate::config::{MockMdFile, TqMdFile};
use crate::hub::HubHandle;
use crate::td::TdHandle;
use crate::tq_protocol::TqRequest;
use crate::tq_ws::TqWs;
use tqsdk_domain::MarketDataPatch;

pub async fn run_mock(config: MockMdFile, hub: HubHandle, td: Option<TdHandle>) {
    let period = Duration::from_millis(config.interval_ms.max(20));
    let mut ticker = tokio::time::interval(period);
    ticker.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
    loop {
        ticker.tick().await;
        if let Some(td) = &td {
            td.set_price(config.symbol.clone(), config.price).await;
        }
        hub.publish_market(json!({
            "quotes": {
                config.symbol.clone(): {
                    "datetime": "2023-11-14 22:13:20.000000",
                    "last_price": config.price,
                    "volume": config.volume,
                    "upper_limit": config.price + 200.0,
                    "lower_limit": config.price - 200.0,
                    "bid_price1": config.price,
                    "ask_price1": config.price + 1.0,
                }
            }
        }))
        .await;
    }
}

#[derive(Clone)]
pub(crate) struct TqMdHandle {
    tx: mpsc::Sender<MdCommand>,
}

#[derive(Clone)]
pub(crate) enum MdHandle {
    Tq(TqMdHandle),
    Ctp(crate::ctp::CtpHandle),
}

impl MdHandle {
    pub fn spawn_tq(config: TqMdFile, hub: HubHandle) -> Self {
        Self::Tq(TqMdHandle::spawn(config, hub))
    }

    pub fn ctp(config: crate::config::CtpTdFile, hub: HubHandle) -> Self {
        Self::Ctp(crate::ctp::CtpHandle::spawn_md(config, hub))
    }

    pub async fn add(&self, symbols: Vec<String>, klines: Vec<(String, i64, i32)>) {
        match self {
            Self::Tq(handle) => handle.add(symbols, klines).await,
            Self::Ctp(handle) => {
                handle.subscribe(symbols).await;
                if !klines.is_empty() {
                    tracing::debug!("CTP MD does not support kline subscriptions");
                }
            }
        }
    }

    pub async fn release(&self, symbols: Vec<String>, klines: Vec<(String, i64)>) {
        match self {
            Self::Tq(handle) => handle.release(symbols, klines).await,
            Self::Ctp(handle) => handle.release(symbols, klines).await,
        }
    }
}

enum MdCommand {
    Add {
        symbols: Vec<String>,
        klines: Vec<(String, i64, i32)>,
    },
    Release {
        symbols: Vec<String>,
        klines: Vec<(String, i64)>,
    },
}

impl TqMdHandle {
    fn spawn(config: TqMdFile, hub: HubHandle) -> Self {
        let (tx, rx) = mpsc::channel(256);
        tokio::spawn(run_tq(config, hub, rx));
        Self { tx }
    }

    async fn add(&self, symbols: Vec<String>, klines: Vec<(String, i64, i32)>) {
        let _ = self.tx.send(MdCommand::Add { symbols, klines }).await;
    }

    async fn release(&self, symbols: Vec<String>, klines: Vec<(String, i64)>) {
        let _ = self.tx.send(MdCommand::Release { symbols, klines }).await;
    }
}

struct TqSubscriptions {
    symbols: BTreeMap<String, usize>,
    klines: BTreeMap<(String, i64), (String, i32, usize)>,
}

impl TqSubscriptions {
    fn new() -> Self {
        Self {
            symbols: BTreeMap::new(),
            klines: BTreeMap::new(),
        }
    }

    fn add(
        &mut self,
        symbols: &[String],
        klines: &[(String, i64, i32)],
    ) -> (bool, Vec<(String, i64)>) {
        let mut new_symbol = false;
        for symbol in symbols {
            if symbol.is_empty() {
                continue;
            }
            let count = self.symbols.entry(symbol.clone()).or_insert(0);
            if *count == 0 {
                new_symbol = true;
            }
            *count += 1;
        }
        let mut new_klines = Vec::new();
        for (symbol, duration, width) in klines {
            if symbol.is_empty() || *duration <= 0 {
                continue;
            }
            let key = (symbol.clone(), *duration);
            if !self.klines.contains_key(&key) {
                new_klines.push(key.clone());
            }
            let chart_id = self
                .klines
                .get(&key)
                .map(|(chart_id, _, _)| chart_id.clone())
                .unwrap_or_else(|| chart_id(symbol, *duration));
            let entry = self
                .klines
                .entry(key)
                .or_insert_with(|| (chart_id, (*width).max(200), 0));
            entry.2 += 1;
            if !self.symbols.contains_key(symbol) {
                self.symbols.insert(symbol.clone(), 1);
                new_symbol = true;
            }
        }
        (new_symbol, new_klines)
    }

    fn release(&mut self, symbols: &[String], klines: &[(String, i64)]) {
        for symbol in symbols {
            if let Some(count) = self.symbols.get_mut(symbol) {
                *count = count.saturating_sub(1);
                if *count == 0 {
                    self.symbols.remove(symbol);
                }
            }
        }
        for key in klines {
            if let Some(entry) = self.klines.get_mut(key) {
                entry.2 = entry.2.saturating_sub(1);
                if entry.2 == 0 {
                    self.klines.remove(key);
                    self.symbols.remove(&key.0);
                }
            }
        }
    }

    fn symbol_list(&self) -> String {
        self.symbols.keys().cloned().collect::<Vec<_>>().join(",")
    }
}

async fn run_tq(config: TqMdFile, hub: HubHandle, mut commands: mpsc::Receiver<MdCommand>) {
    let port = config.port.parse::<u16>().unwrap_or(443);
    let mut subscriptions = TqSubscriptions::new();
    loop {
        let mut ws = match TqWs::connect(&config.host, port, &config.path, None).await {
            Ok(ws) => {
                tracing::info!(host = %config.host, port, "TQ MD connected");
                ws
            }
            Err(error) => {
                tracing::warn!(%error, "TQ MD connect failed");
                tokio::time::sleep(Duration::from_secs(2)).await;
                continue;
            }
        };
        if send_quote_subscription(&mut ws, &subscriptions)
            .await
            .is_err()
        {
            continue;
        }
        for ((symbol, duration), (_, width, _)) in &subscriptions.klines {
            if send_chart(&mut ws, &subscriptions, symbol, *duration)
                .await
                .is_err()
            {
                break;
            }
            let _ = width;
        }
        let mut peek_outstanding = false;
        if !subscriptions.symbols.is_empty() {
            let _ = ws.send_request(&TqRequest::PeekMessage).await;
            peek_outstanding = true;
        }
        loop {
            tokio::select! {
                message = ws.recv_message() => {
                    match message {
                        Ok(message) => {
                            peek_outstanding = false;
                            match message {
                                crate::tq_protocol::TqMessage::RtnData { data } => {
                                    let merged = normalize_rtn_data(&Value::Array(data), &subscriptions);
                                    if merged_has_data(&merged) {
                                        hub.publish_market_patch(&MarketDataPatch::from_value(&merged))
                                            .await;
                                    }
                                }
                                crate::tq_protocol::TqMessage::RspLogin { code, msg }
                                    if code != 0 =>
                                {
                                    tracing::warn!(code, msg = %msg, "TQ MD login rejected");
                                }
                                _ => {}
                            }
                            if !subscriptions.symbols.is_empty() && !peek_outstanding {
                                if ws.send_request(&TqRequest::PeekMessage).await.is_err() {
                                    break;
                                }
                                peek_outstanding = true;
                            }
                        }
                        Err(error) => {
                            tracing::warn!(%error, "TQ MD frame failed");
                            break;
                        }
                    }
                }
                command = commands.recv() => {
                    match command {
                        Some(MdCommand::Add { symbols, klines }) => {
                            let (new_symbol, new_klines) = subscriptions.add(&symbols, &klines);
                            tracing::debug!(
                                symbols = subscriptions.symbols.len(),
                                klines = subscriptions.klines.len(),
                                new_symbol,
                                new_klines = new_klines.len(),
                                "TQ MD subscription updated"
                            );
                            if new_symbol && send_quote_subscription(&mut ws, &subscriptions).await.is_err() {
                                break;
                            }
                            for (symbol, duration) in new_klines {
                                if send_chart(&mut ws, &subscriptions, &symbol, duration).await.is_err() {
                                    break;
                                }
                            }
                            if !subscriptions.symbols.is_empty()
                                && !peek_outstanding
                                && ws.send_request(&TqRequest::PeekMessage).await.is_ok()
                            {
                                peek_outstanding = true;
                            }
                        }
                        Some(MdCommand::Release { symbols, klines }) => {
                            subscriptions.release(&symbols, &klines);
                            tracing::debug!(
                                symbols = subscriptions.symbols.len(),
                                klines = subscriptions.klines.len(),
                                "TQ MD subscription released"
                            );
                            let _ = send_quote_subscription(&mut ws, &subscriptions).await;
                        }
                        None => return,
                    }
                }
            }
        }
        tracing::warn!("TQ MD disconnected; reconnecting");
        tokio::time::sleep(Duration::from_secs(2)).await;
    }
}

async fn send_quote_subscription(
    ws: &mut TqWs,
    subscriptions: &TqSubscriptions,
) -> Result<(), String> {
    let ins_list = subscriptions.symbol_list();
    if ins_list.is_empty() {
        return Ok(());
    }
    ws.send_request(&TqRequest::SubscribeQuote { ins_list })
        .await
}

async fn send_chart(
    ws: &mut TqWs,
    subscriptions: &TqSubscriptions,
    symbol: &str,
    duration: i64,
) -> Result<(), String> {
    let Some((chart_id, width, _)) = subscriptions.klines.get(&(symbol.to_string(), duration))
    else {
        return Ok(());
    };
    ws.send_request(&TqRequest::SetChart {
        chart_id: chart_id.clone(),
        ins_list: symbol.to_string(),
        duration,
        view_width: i64::from(*width),
        focus_datetime: None,
        focus_position: None,
    })
    .await
}

fn chart_id(symbol: &str, duration: i64) -> String {
    use std::hash::{Hash, Hasher};
    let mut hasher = std::collections::hash_map::DefaultHasher::new();
    symbol.hash(&mut hasher);
    duration.hash(&mut hasher);
    let value = hasher.finish();
    format!("{value:016x}{:016x}", value ^ 0x9e37_79b9_7f4a_7c15)
}

fn normalize_rtn_data(data: &Value, subscriptions: &TqSubscriptions) -> Value {
    let mut quotes = Map::new();
    let mut klines = Map::new();
    let Some(patches) = data.as_array() else {
        return Value::Object(Map::new());
    };
    for patch in patches {
        if let Some(patch_quotes) = patch.get("quotes").and_then(Value::as_object) {
            for (symbol, fields) in patch_quotes {
                if !subscriptions.symbols.contains_key(symbol) {
                    continue;
                }
                let Some(fields) = fields.as_object() else {
                    continue;
                };
                let target = quotes
                    .entry(symbol.clone())
                    .or_insert_with(|| Value::Object(Map::new()));
                if let Value::Object(target) = target {
                    for (key, value) in fields {
                        if drop_level(key) {
                            continue;
                        }
                        if key == "amount" {
                            target.insert("turnover".to_string(), value.clone());
                        } else {
                            target.insert(key.clone(), value.clone());
                        }
                    }
                }
            }
        }
        if let Some(patch_klines) = patch.get("klines").and_then(Value::as_object) {
            for (symbol, durations) in patch_klines {
                let Some(durations) = durations.as_object() else {
                    continue;
                };
                for (duration, payload) in durations {
                    let Ok(duration_ns) = duration.parse::<i64>() else {
                        continue;
                    };
                    if !subscriptions
                        .klines
                        .contains_key(&(symbol.clone(), duration_ns))
                    {
                        continue;
                    }
                    let Some(rows) = payload.get("data").and_then(Value::as_object) else {
                        continue;
                    };
                    if rows.is_empty() {
                        continue;
                    }
                    let mut numeric: Vec<(i64, &Value)> = rows
                        .iter()
                        .filter_map(|(id, bar)| id.parse::<i64>().ok().map(|id| (id, bar)))
                        .collect();
                    numeric.sort_by_key(|(id, _)| *id);
                    let bars: Vec<Value> =
                        numeric.into_iter().map(|(_, bar)| bar.clone()).collect();
                    let per_symbol = klines
                        .entry(symbol.clone())
                        .or_insert_with(|| Value::Object(Map::new()));
                    if let Value::Object(per_symbol) = per_symbol {
                        per_symbol.insert(duration.clone(), Value::Array(bars));
                    }
                }
            }
        }
    }
    let mut out = Map::new();
    if !quotes.is_empty() {
        out.insert("quotes".to_string(), Value::Object(quotes));
    }
    if !klines.is_empty() {
        out.insert("klines".to_string(), Value::Object(klines));
    }
    Value::Object(out)
}

fn merged_has_data(value: &Value) -> bool {
    value
        .get("quotes")
        .and_then(Value::as_object)
        .is_some_and(|quotes| !quotes.is_empty())
        || value
            .get("klines")
            .and_then(Value::as_object)
            .is_some_and(|klines| !klines.is_empty())
}

fn drop_level(key: &str) -> bool {
    for prefix in ["bid_price", "ask_price", "bid_volume", "ask_volume"] {
        if let Some(level) = key.strip_prefix(prefix)
            && level.parse::<u32>().is_ok_and(|level| level > 5)
        {
            return true;
        }
    }
    false
}
