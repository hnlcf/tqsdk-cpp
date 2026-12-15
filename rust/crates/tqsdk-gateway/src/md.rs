use std::collections::BTreeMap;
use std::time::Duration;

use serde_json::{Map, Value, json};
use tokio::sync::mpsc;

use crate::config::{MockMdFile, TqMdFile};
use crate::hub::HubHandle;
use crate::td::TdHandle;
use crate::tq_protocol::{TqMessage, TqRequest};
use crate::tq_ws::TqWs;
use tqsdk_domain::MarketDataPatch;
use tqsdk_tq::normalize::drop_level;

#[cfg(test)]
const RECONNECT_DELAY: Duration = Duration::from_millis(40);
#[cfg(not(test))]
const RECONNECT_DELAY: Duration = Duration::from_secs(2);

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

    pub(crate) async fn shutdown(&self) {
        if let Self::Ctp(handle) = self {
            handle.shutdown().await;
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

struct KlineSubscription {
    chart_id: String,
    width: i32,
    refs: usize,
}

struct TqSubscriptions {
    symbols: BTreeMap<String, usize>,
    klines: BTreeMap<(String, i64), KlineSubscription>,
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
        let mut charts_to_send = Vec::new();
        for (symbol, duration, width) in klines {
            if symbol.is_empty() || *duration <= 0 {
                continue;
            }
            let key = (symbol.clone(), *duration);
            let requested_width = (*width).max(200);
            if let Some(existing) = self.klines.get_mut(&key) {
                existing.refs += 1;
                if requested_width > existing.width {
                    existing.width = requested_width;
                    charts_to_send.push(key);
                }
                continue;
            }
            self.klines.insert(
                key.clone(),
                KlineSubscription {
                    chart_id: chart_id(symbol, *duration),
                    width: requested_width,
                    refs: 1,
                },
            );
            charts_to_send.push(key);
            // Each distinct kline keeps one quote reference on its symbol;
            // direct quote subscriptions and sibling klines share the symbol
            // entry only through the reference count.
            let count = self.symbols.entry(symbol.clone()).or_insert(0);
            if *count == 0 {
                new_symbol = true;
            }
            *count += 1;
        }
        (new_symbol, charts_to_send)
    }

    fn release(&mut self, symbols: &[String], klines: &[(String, i64)]) {
        for symbol in symbols {
            let mut remove = false;
            if let Some(count) = self.symbols.get_mut(symbol) {
                *count = count.saturating_sub(1);
                remove = *count == 0;
            }
            if remove {
                self.symbols.remove(symbol);
            }
        }
        for key in klines {
            let mut removed = false;
            if let Some(entry) = self.klines.get_mut(key) {
                entry.refs = entry.refs.saturating_sub(1);
                removed = entry.refs == 0;
            }
            if removed {
                self.klines.remove(key);
                let mut remove_symbol = false;
                if let Some(count) = self.symbols.get_mut(&key.0) {
                    *count = count.saturating_sub(1);
                    remove_symbol = *count == 0;
                }
                if remove_symbol {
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
    let mut reconnect_delay = RECONNECT_DELAY;
    loop {
        let mut ws = match TqWs::connect(&config.host, port, &config.path, None).await {
            Ok(ws) => {
                tracing::info!(host = %config.host, port, "TQ MD connected");
                reconnect_delay = RECONNECT_DELAY;
                ws
            }
            Err(error) => {
                tracing::warn!(%error, "TQ MD connect failed");
                tokio::time::sleep(reconnect_delay).await;
                reconnect_delay = (reconnect_delay * 2).min(Duration::from_secs(30));
                continue;
            }
        };
        if let Err(error) = initialize_session(&mut ws, &subscriptions).await {
            tracing::warn!(%error, "TQ MD subscription init failed");
            tokio::time::sleep(reconnect_delay).await;
            reconnect_delay = (reconnect_delay * 2).min(Duration::from_secs(30));
            continue;
        }
        let mut peek_outstanding = !subscriptions.symbols.is_empty();
        let mut disconnected = false;
        while !disconnected {
            tokio::select! {
                message = ws.recv_message() => {
                    match message {
                        Ok(TqMessage::RtnData { data }) => {
                            peek_outstanding = false;
                            let merged = normalize_rtn_data(&Value::Array(data), &subscriptions);
                            if merged_has_data(&merged) {
                                hub.publish_market_patch(&MarketDataPatch::from_value(&merged))
                                    .await;
                            }
                            if !subscriptions.symbols.is_empty() {
                                if ws.send_request(&TqRequest::PeekMessage).await.is_err() {
                                    disconnected = true;
                                } else {
                                    peek_outstanding = true;
                                }
                            }
                        }
                        Ok(TqMessage::RspLogin { code, msg }) if code != 0 => {
                            tracing::warn!(code, msg = %msg, "TQ MD login rejected");
                            disconnected = true;
                        }
                        Ok(_) => {}
                        Err(error) => {
                            tracing::warn!(%error, "TQ MD frame failed");
                            disconnected = true;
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
                            if new_symbol
                                && send_quote_subscription(&mut ws, &subscriptions).await.is_err()
                            {
                                disconnected = true;
                                continue;
                            }
                            for (symbol, duration) in new_klines {
                                let Some(kline) =
                                    subscriptions.klines.get(&(symbol.clone(), duration))
                                else {
                                    continue;
                                };
                                let chart_id = kline.chart_id.clone();
                                let width = kline.width;
                                if send_chart(&mut ws, &symbol, duration, &chart_id, width)
                                    .await
                                    .is_err()
                                {
                                    disconnected = true;
                                    break;
                                }
                            }
                            if !disconnected
                                && !subscriptions.symbols.is_empty()
                                && !peek_outstanding
                            {
                                match ws.send_request(&TqRequest::PeekMessage).await {
                                    Ok(()) => peek_outstanding = true,
                                    Err(error) => {
                                        tracing::warn!(%error, "TQ MD peek failed");
                                        disconnected = true;
                                    }
                                }
                            }
                        }
                        Some(MdCommand::Release { symbols, klines }) => {
                            let before = subscriptions.symbol_list();
                            subscriptions.release(&symbols, &klines);
                            let after = subscriptions.symbol_list();
                            tracing::debug!(
                                symbols = subscriptions.symbols.len(),
                                klines = subscriptions.klines.len(),
                                "TQ MD subscription released"
                            );
                            // TQ has no soft unsubscribe: resend the remaining
                            // full quote list if it changed and is non-empty.
                            if before != after
                                && !after.is_empty()
                                && send_quote_subscription(&mut ws, &subscriptions).await.is_err()
                            {
                                disconnected = true;
                            }
                        }
                        None => return,
                    }
                }
            }
        }
        tracing::warn!("TQ MD disconnected; reconnecting");
        tokio::time::sleep(reconnect_delay).await;
        reconnect_delay = (reconnect_delay * 2).min(Duration::from_secs(30));
    }
}

async fn initialize_session(ws: &mut TqWs, subscriptions: &TqSubscriptions) -> Result<(), String> {
    send_quote_subscription(ws, subscriptions).await?;
    for ((symbol, duration), kline) in &subscriptions.klines {
        send_chart(ws, symbol, *duration, &kline.chart_id, kline.width).await?;
    }
    if !subscriptions.symbols.is_empty() {
        ws.send_request(&TqRequest::PeekMessage).await?;
    }
    Ok(())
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
    symbol: &str,
    duration: i64,
    chart_id: &str,
    width: i32,
) -> Result<(), String> {
    ws.send_request(&TqRequest::SetChart {
        chart_id: chart_id.to_string(),
        ins_list: symbol.to_string(),
        duration,
        view_width: i64::from(width),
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
                        // MarketDataPatch expects `{reset, bars}` per duration;
                        // wrapping here keeps the hub wire schema typed instead
                        // of dropping bare `data` arrays.
                        per_symbol.insert(duration.clone(), json!({"bars": bars}));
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

#[cfg(test)]
mod tests {
    use super::*;
    use crate::hub::{HubEvent, HubHandle};
    use crate::tq_mock::MockTqConnection;
    use crate::tq_ws::TestPlain;
    use tokio::net::TcpListener;

    #[test]
    fn subscriptions_keep_quote_refs_across_klines() {
        let mut subs = TqSubscriptions::new();
        let symbol = "SHFE.rb2701".to_string();
        let (new_symbol, new_klines) =
            subs.add(std::slice::from_ref(&symbol), &[(symbol.clone(), 60, 200)]);
        assert!(new_symbol);
        assert_eq!(new_klines, vec![(symbol.clone(), 60)]);
        assert_eq!(subs.symbols.get(&symbol), Some(&2));
        assert_eq!(subs.klines.len(), 1);

        subs.release(&[], &[(symbol.clone(), 60)]);
        assert_eq!(subs.symbols.get(&symbol), Some(&1));
        assert!(subs.klines.is_empty());
        assert_eq!(subs.symbol_list(), symbol);

        let (new_symbol, new_klines) = subs.add(
            &[],
            &[(symbol.clone(), 60, 200), (symbol.clone(), 300, 200)],
        );
        assert!(!new_symbol);
        assert_eq!(new_klines.len(), 2);
        assert_eq!(subs.symbols.get(&symbol), Some(&3));
        subs.release(&[], &[(symbol.clone(), 60)]);
        assert_eq!(subs.symbols.get(&symbol), Some(&2));
        assert_eq!(subs.klines.len(), 1);
        subs.release(std::slice::from_ref(&symbol), &[(symbol.clone(), 300)]);
        assert!(!subs.symbols.contains_key(&symbol));
        assert!(subs.klines.is_empty());

        let (_, new_klines) = subs.add(std::slice::from_ref(&symbol), &[]);
        assert!(new_klines.is_empty());
        subs.release(std::slice::from_ref(&symbol), &[]);
        assert!(subs.symbol_list().is_empty());
    }

    #[test]
    fn normalize_rtn_data_filters_maps_and_sorts() {
        let mut subs = TqSubscriptions::new();
        subs.add(
            &["SHFE.rb2701".to_string()],
            &[("SHFE.rb2701".to_string(), 60, 200)],
        );
        let merged = normalize_rtn_data(
            &json!([
                {
                    "quotes": {
                        "SHFE.rb2701": {
                            "last_price": 3800.0,
                            "amount": 12345.0,
                            "bid_price6": 1.0,
                            "ask_volume9": 9,
                            "bid_price1": 3799.0
                        },
                        "SHFE.ag2701": {"last_price": 7000.0}
                    }
                },
                {
                    "klines": {
                        "SHFE.rb2701": {
                            "60": {
                                "data": {
                                    "2": {"datetime": 2, "close": 12.0},
                                    "1": {"datetime": 1, "close": 11.0}
                                }
                            }
                        }
                    }
                }
            ]),
            &subs,
        );
        let quote = &merged["quotes"]["SHFE.rb2701"];
        assert_eq!(quote["last_price"], 3800.0);
        assert_eq!(quote["turnover"], 12345.0);
        assert_eq!(quote["bid_price1"], 3799.0);
        assert!(quote.get("bid_price6").is_none());
        assert!(quote.get("ask_volume9").is_none());
        assert!(merged["quotes"].get("SHFE.ag2701").is_none());
        let bars = merged["klines"]["SHFE.rb2701"]["60"]["bars"]
            .as_array()
            .expect("kline bars");
        assert_eq!(bars.len(), 2);
        assert_eq!(bars[0]["datetime"], 1);
        assert_eq!(bars[1]["datetime"], 2);
        let typed = MarketDataPatch::from_value(&merged);
        let kline = typed
            .klines
            .get(&("SHFE.rb2701".to_string(), 60))
            .expect("typed kline patch");
        assert_eq!(kline.bars.len(), 2);
        assert_eq!(kline.bars[0].datetime, 1);
        assert_eq!(kline.bars[1].close, Some(12.0));
        assert!(merged_has_data(&merged));
        assert!(!merged_has_data(&json!({})));
        assert!(drop_level("bid_price6"));
        assert!(!drop_level("bid_price5"));
        assert_eq!(chart_id("X", 1), chart_id("X", 1));
        assert_ne!(chart_id("X", 1), chart_id("X", 2));
    }

    async fn recv_until(
        conn: &mut MockTqConnection,
        mut predicate: impl FnMut(&Value) -> bool,
    ) -> Value {
        for _ in 0..16 {
            let value = tokio::time::timeout(Duration::from_secs(2), conn.recv_json())
                .await
                .expect("mock recv timeout")
                .expect("mock recv");
            if predicate(&value) {
                return value;
            }
        }
        panic!("expected TQ request not received");
    }

    #[tokio::test]
    async fn md_reconnects_and_resubscribes_after_disconnect() {
        let _plain = TestPlain::enable();
        let listener = TcpListener::bind("127.0.0.1:0").await.expect("bind");
        let addr = listener.local_addr().expect("addr");
        let config = TqMdFile {
            host: "127.0.0.1".to_string(),
            port: addr.port().to_string(),
            path: "/t/md/front/mobile".to_string(),
        };
        let hub = HubHandle::spawn();
        let mut events = hub.subscribe();
        let (command_tx, command_rx) = mpsc::channel(8);
        let feed = tokio::spawn(run_tq(config, hub, command_rx));

        command_tx
            .send(MdCommand::Add {
                symbols: vec!["SHFE.rb2701".to_string()],
                klines: vec![],
            })
            .await
            .expect("add command");

        let server = tokio::spawn(async move {
            let mut first = MockTqConnection::accept(&listener)
                .await
                .expect("first accept");
            recv_until(&mut first, |value| {
                value["aid"] == "subscribe_quote" && value["ins_list"] == "SHFE.rb2701"
            })
            .await;
            recv_until(&mut first, |value| value["aid"] == "peek_message").await;
            first
                .send_json(&json!({
                    "aid": "rtn_data",
                    "data": [{
                        "quotes": {
                            "SHFE.rb2701": {
                                "last_price": 3800.0,
                                "amount": 12345.0,
                                "bid_price6": 999.0
                            },
                            "SHFE.ag2701": {"last_price": 7000.0}
                        }
                    }]
                }))
                .await
                .expect("first quote");
            recv_until(&mut first, |value| value["aid"] == "peek_message").await;
            first.close().await;

            let mut second = MockTqConnection::accept(&listener)
                .await
                .expect("second accept");
            recv_until(&mut second, |value| {
                value["aid"] == "subscribe_quote" && value["ins_list"] == "SHFE.rb2701"
            })
            .await;
            recv_until(&mut second, |value| value["aid"] == "peek_message").await;
            second
                .send_json(&json!({
                    "aid": "rtn_data",
                    "data": [{
                        "quotes": {
                            "SHFE.rb2701": {"last_price": 3900.0}
                        }
                    }]
                }))
                .await
                .expect("second quote");
            recv_until(&mut second, |value| value["aid"] == "peek_message").await;
            second.close().await;
        });

        let first = tokio::time::timeout(Duration::from_secs(2), events.recv())
            .await
            .expect("first hub timeout")
            .expect("first hub event");
        let HubEvent::Market(body) = first.as_ref() else {
            panic!("expected market event");
        };
        let quote = &body["data"]["quotes"]["SHFE.rb2701"];
        assert_eq!(quote["last_price"], 3800.0);
        assert_eq!(quote["turnover"], 12345.0);
        assert!(quote.get("bid_price6").is_none());
        assert!(body["data"]["quotes"].get("SHFE.ag2701").is_none());

        let second = tokio::time::timeout(Duration::from_secs(2), events.recv())
            .await
            .expect("second hub timeout")
            .expect("second hub event");
        let HubEvent::Market(body) = second.as_ref() else {
            panic!("expected market event");
        };
        assert_eq!(body["data"]["quotes"]["SHFE.rb2701"]["last_price"], 3900.0);

        server.await.expect("mock server");
        feed.abort();
    }
}
