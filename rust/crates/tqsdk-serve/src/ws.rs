use std::collections::{BTreeMap, BTreeSet, HashMap};
use std::sync::Arc;
use std::time::Duration;

use axum::extract::ws::{Message, WebSocket};
use futures_util::{SinkExt, StreamExt};
use serde_json::{Map, Value, json};
use tokio::sync::{broadcast, mpsc};

use crate::actor::{ActorHandle, NodeEvent, SnapshotRequest};
use crate::http::now_ns;
use crate::topic::WsTopic;

#[derive(Debug, Default)]
struct WsSubscriptions {
    symbols: BTreeSet<String>,
    klines: BTreeMap<(String, i64), i32>,
    topics: BTreeSet<WsTopic>,
}

#[derive(Debug, Default)]
struct LastSent {
    account: Option<Value>,
    orders: BTreeMap<String, Value>,
    trades: BTreeMap<String, Value>,
    positions: BTreeMap<String, Value>,
}

#[derive(Debug, Clone)]
struct KlineRequest {
    symbol: String,
    duration_ns: i64,
    view_width: i32,
}

pub async fn handle_ws(actor: ActorHandle, socket: WebSocket, query: HashMap<String, String>) {
    let accepted = actor.ws_join().await.unwrap_or(false);
    if !accepted {
        tracing::warn!("websocket client rejected: max_clients reached");
        let settings = actor.settings();
        let mut socket = socket;
        let value = json!({"type": "error", "error": "too many websocket clients"});
        let message = if settings.ws_binary {
            Message::Binary(tqsdk_ipc::msgpack::encode(&value).into())
        } else {
            Message::Text(value.to_string().into())
        };
        let _ = socket.send(message).await;
        return;
    }
    let settings = actor.settings();
    let binary = match query
        .get("encoding")
        .map(|value| value.to_ascii_lowercase())
    {
        Some(value) if value == "msgpack" => true,
        Some(value) if value == "json" => false,
        Some(_) => settings.ws_binary,
        None => settings.ws_binary,
    };
    let welcome = json!({
        "type": "welcome",
        "protocol": 1,
        "heartbeat_interval_ms": settings.heartbeat_interval_ms,
        "encoding": if binary { "msgpack" } else { "json" },
    });
    let (mut sink, mut stream) = socket.split();
    let (out_tx, out_rx) = mpsc::channel::<Message>(settings.max_queue.max(1));
    let (writer_error_tx, mut writer_error_rx) = mpsc::channel::<String>(1);
    let ws_metrics = actor.ws_metrics();
    let writer_metrics = ws_metrics.clone();
    let writer_task = tokio::spawn(async move {
        let mut rx = out_rx;
        while let Some(message) = rx.recv().await {
            let size = message_len(&message);
            if sink.send(message).await.is_err() {
                let _ = writer_error_tx
                    .send("websocket write failed".to_string())
                    .await;
                return;
            }
            writer_metrics.dequeue(size);
        }
    });

    let mut client = WsClient {
        actor: actor.clone(),
        binary,
        subscriptions: WsSubscriptions::default(),
        last: LastSent::default(),
        seq: 0,
        dropped: 0,
        settings,
        out_tx,
        ws_metrics,
        pending_resync: false,
    };
    if !client.send_value(&welcome).await {
        cleanup_ws(&actor, &client.subscriptions).await;
        actor.ws_leave().await.ok();
        writer_task.abort();
        return;
    }

    tracing::info!(
        encoding = if binary { "msgpack" } else { "json" },
        "websocket client connected"
    );
    let mut events = actor.subscribe_events();
    let heartbeat_period =
        Duration::from_millis(client.settings.heartbeat_interval_ms.max(1) as u64);
    let mut heartbeat = tokio::time::interval_at(
        tokio::time::Instant::now() + heartbeat_period,
        heartbeat_period,
    );
    heartbeat.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
    let mut resync_tick = tokio::time::interval(Duration::from_millis(50));
    resync_tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);

    loop {
        tokio::select! {
            message = stream.next() => {
                match message {
                    Some(Ok(Message::Text(text))) => {
                        match serde_json::from_str::<Value>(text.as_str()) {
                            Ok(value) => {
                                if !client.handle_client_value(value).await {
                                    break;
                                }
                            }
                            Err(_) => {
                                if !client.send_error("invalid json").await {
                                    break;
                                }
                            }
                        }
                    }
                    Some(Ok(Message::Binary(bytes))) => {
                        match tqsdk_ipc::msgpack::decode(&bytes) {
                            Ok(value) => {
                                if !client.handle_client_value(value).await {
                                    break;
                                }
                            }
                            Err(_) => {
                                if !client.send_error("invalid msgpack").await {
                                    break;
                                }
                            }
                        }
                    }
                    Some(Ok(Message::Ping(payload))) => {
                        if !client.enqueue_message(Message::Pong(payload)).await {
                            break;
                        }
                    }
                    Some(Ok(Message::Pong(_))) => {}
                    Some(Ok(Message::Close(_))) | None => break,
                    Some(Err(_)) => break,
                }
            }
            event = events.recv() => {
                match event {
                    Ok(event) => {
                        if !client.send_event(event).await {
                            break;
                        }
                    }
                    Err(broadcast::error::RecvError::Lagged(skipped)) => {
                        client.dropped = client.dropped.saturating_add(skipped as usize);
                        client.actor.ws_drop().await.ok();
                        if client.settings.slow_consumer_close_after > 0
                            && client.dropped >= client.settings.slow_consumer_close_after
                        {
                            client.actor.ws_slow_close().await.ok();
                            break;
                        }
                        if !client.send_snapshot().await {
                            break;
                        }
                    }
                    Err(broadcast::error::RecvError::Closed) => break,
                }
            }
            error = writer_error_rx.recv() => {
                tracing::debug!(?error, "websocket writer stopped");
                break;
            }
            _ = heartbeat.tick() => {
                if !client.enqueue_message(Message::Ping(Vec::new().into())).await {
                    break;
                }
            }
            _ = resync_tick.tick(), if client.pending_resync => {
                if client.settings.max_queue_bytes == 0
                    || client.ws_metrics.queued_bytes.load(std::sync::atomic::Ordering::Relaxed)
                        < client.settings.max_queue_bytes
                {
                    client.pending_resync = false;
                    if !client.send_snapshot().await {
                        break;
                    }
                }
            }
        }
    }

    cleanup_ws(&actor, &client.subscriptions).await;
    actor.ws_leave().await.ok();
    writer_task.abort();
    tracing::info!("websocket client disconnected");
}

async fn cleanup_ws(actor: &ActorHandle, subscriptions: &WsSubscriptions) {
    let symbols: Vec<String> = subscriptions.symbols.iter().cloned().collect();
    let klines: Vec<(String, i64)> = subscriptions.klines.keys().cloned().collect();
    if !symbols.is_empty() || !klines.is_empty() {
        actor.ws_remove(symbols, klines).await.ok();
    }
}

struct WsClient {
    actor: ActorHandle,
    binary: bool,
    subscriptions: WsSubscriptions,
    last: LastSent,
    seq: u64,
    dropped: usize,
    settings: Arc<crate::actor::ServeSettings>,
    out_tx: mpsc::Sender<Message>,
    ws_metrics: Arc<crate::actor::WsMetrics>,
    pending_resync: bool,
}

impl WsClient {
    fn encode_value(&self, value: &Value) -> Option<(Message, usize)> {
        if self.binary {
            let bytes = tqsdk_ipc::msgpack::encode(value);
            let size = bytes.len();
            Some((Message::Binary(bytes.into()), size))
        } else {
            let text = serde_json::to_string(value).ok()?;
            let size = text.len();
            Some((Message::Text(text.into()), size))
        }
    }

    async fn send_value(&mut self, value: &Value) -> bool {
        let Some((message, size)) = self.encode_value(value) else {
            return false;
        };
        self.enqueue_with_size(message, size).await
    }

    async fn enqueue_message(&mut self, message: Message) -> bool {
        let size = message_len(&message);
        self.enqueue_with_size(message, size).await
    }

    async fn enqueue_with_size(&mut self, message: Message, size: usize) -> bool {
        use std::sync::atomic::Ordering;
        let current = self.ws_metrics.queued_bytes.load(Ordering::Relaxed);
        if self.settings.max_queue_bytes > 0
            && current.saturating_add(size) > self.settings.max_queue_bytes
        {
            if self.on_slow_consumer().await {
                return false;
            }
            self.pending_resync = true;
            return true;
        }
        match self.out_tx.try_send(message) {
            Ok(()) => {
                self.ws_metrics.enqueue(size);
                true
            }
            Err(mpsc::error::TrySendError::Full(_)) => {
                if self.on_slow_consumer().await {
                    return false;
                }
                self.pending_resync = true;
                true
            }
            Err(mpsc::error::TrySendError::Closed(_)) => false,
        }
    }

    async fn on_slow_consumer(&mut self) -> bool {
        self.dropped = self.dropped.saturating_add(1);
        self.actor.ws_drop().await.ok();
        if self.settings.slow_consumer_close_after > 0
            && self.dropped >= self.settings.slow_consumer_close_after
        {
            self.actor.ws_slow_close().await.ok();
            return true;
        }
        false
    }

    async fn send_error(&mut self, message: &str) -> bool {
        self.send_value(&json!({"type": "error", "error": message}))
            .await
    }

    async fn send_snapshot(&mut self) -> bool {
        let request = SnapshotRequest {
            symbols: self.subscriptions.symbols.iter().cloned().collect(),
            klines: self.subscriptions.klines.keys().cloned().collect(),
            topics: self.subscriptions.topics.iter().cloned().collect(),
        };
        let data = match self.actor.snapshot(request).await {
            Ok(data) => data,
            Err(_) => return false,
        };
        if let Value::Object(object) = &data {
            self.last.account = object.get("account").cloned();
            self.last.orders = entity_map(object.get("orders"));
            self.last.trades = entity_map(object.get("trades"));
            self.last.positions = entity_map(object.get("positions"));
        }
        self.send_value(&json!({"type": "snapshot", "data": data}))
            .await
    }

    async fn handle_client_value(&mut self, value: Value) -> bool {
        let Some(object) = value.as_object() else {
            return self
                .send_error("client message must be a JSON object")
                .await;
        };
        let Some(op) = object.get("op").and_then(Value::as_str) else {
            return self.send_error("missing op").await;
        };
        match op {
            "ping" => self.send_value(&json!({"type": "pong"})).await,
            "subscribe" => self.handle_subscribe(object).await,
            "unsubscribe" => self.handle_unsubscribe(object).await,
            "" => self.send_error("missing op").await,
            unknown => self.send_error(&format!("unknown op: {unknown}")).await,
        }
    }

    async fn handle_subscribe(&mut self, object: &Map<String, Value>) -> bool {
        let mut symbols = parse_strings(object.get("symbols"), true);
        symbols.sort();
        symbols.dedup();
        let mut kline_echo = Vec::new();
        let mut kline_requests = Vec::new();
        for kline in parse_klines(object.get("klines"), true) {
            kline_echo.push(kline_echo_value(&kline));
            kline_requests.push(kline);
        }
        kline_echo.sort_by(|left, right| {
            left["symbol"]
                .as_str()
                .cmp(&right["symbol"].as_str())
                .then_with(|| {
                    left["duration_ns"]
                        .as_i64()
                        .cmp(&right["duration_ns"].as_i64())
                })
        });

        let new_symbols: Vec<String> = symbols
            .iter()
            .filter(|symbol| !self.subscriptions.symbols.contains(*symbol))
            .cloned()
            .collect();
        let mut kline_adds = Vec::new();
        let mut kline_updates = BTreeMap::new();
        let mut width_released = Vec::new();
        for kline in &kline_requests {
            let key = (kline.symbol.clone(), kline.duration_ns);
            let width = kline.view_width.max(200);
            match self.subscriptions.klines.get(&key).copied() {
                None => {
                    kline_adds.push((kline.symbol.clone(), kline.duration_ns, width));
                    kline_updates.insert(key, width);
                }
                Some(existing) if width > existing => {
                    width_released.push(key.clone());
                    kline_adds.push((kline.symbol.clone(), kline.duration_ns, width));
                    kline_updates.insert(key, width);
                }
                Some(_) => {}
            }
        }
        for symbol in &symbols {
            self.subscriptions.symbols.insert(symbol.clone());
        }
        self.subscriptions.klines.extend(kline_updates);
        if !width_released.is_empty() {
            self.actor.ws_remove(Vec::new(), width_released).await.ok();
        }
        if !new_symbols.is_empty() || !kline_adds.is_empty() {
            tracing::debug!(
                symbols = new_symbols.len(),
                klines = kline_adds.len(),
                "ws subscribe"
            );
            self.actor.ws_add(new_symbols, kline_adds).await.ok();
        }

        let mut topics = parse_topics(object.get("topics"));
        topics.sort();
        topics.dedup();
        self.subscriptions.topics = topics.iter().cloned().collect();
        let subscribed = json!({
            "type": "subscribed",
            "symbols": symbols,
            "klines": kline_echo,
            "topics": topics.iter().map(WsTopic::as_str).collect::<Vec<_>>(),
        });
        if !self.send_value(&subscribed).await {
            return false;
        }
        self.send_snapshot().await
    }

    async fn handle_unsubscribe(&mut self, object: &Map<String, Value>) -> bool {
        let mut symbols = parse_strings(object.get("symbols"), false);
        symbols.sort();
        symbols.dedup();
        let klines = parse_klines(object.get("klines"), false);
        let mut kline_echo = Vec::new();
        let mut removed_symbols = Vec::new();
        let mut removed_klines = Vec::new();
        for symbol in &symbols {
            if self.subscriptions.symbols.remove(symbol) {
                removed_symbols.push(symbol.clone());
            }
        }
        for kline in &klines {
            kline_echo.push(json!({
                "symbol": kline.symbol,
                "duration_ns": kline.duration_ns,
            }));
            let key = (kline.symbol.clone(), kline.duration_ns);
            if self.subscriptions.klines.remove(&key).is_some() {
                removed_klines.push(key);
            }
        }
        if !removed_symbols.is_empty() || !removed_klines.is_empty() {
            tracing::debug!(
                symbols = removed_symbols.len(),
                klines = removed_klines.len(),
                "ws unsubscribe"
            );
            self.actor
                .ws_remove(removed_symbols, removed_klines)
                .await
                .ok();
        }
        self.send_value(&json!({
            "type": "unsubscribed",
            "symbols": symbols,
            "klines": kline_echo,
        }))
        .await
    }

    async fn send_event(&mut self, event: Arc<NodeEvent>) -> bool {
        let mut diff = Map::new();
        match event.as_ref() {
            NodeEvent::Market(delta) => {
                let mut quotes = Map::new();
                for (symbol, change) in &delta.quotes {
                    if !self.subscriptions.symbols.contains(symbol) {
                        continue;
                    }
                    let fields = change.to_json();
                    if fields.as_object().is_some_and(|fields| !fields.is_empty()) {
                        quotes.insert(symbol.clone(), fields);
                    }
                }
                if !quotes.is_empty() {
                    diff.insert("quotes".to_string(), Value::Object(quotes));
                }
                let mut klines = Map::new();
                for ((symbol, duration_ns), change) in &delta.klines {
                    let key = (symbol.clone(), *duration_ns);
                    if !self.subscriptions.klines.contains_key(&key) {
                        continue;
                    }
                    let per_symbol = klines
                        .entry(symbol.clone())
                        .or_insert_with(|| Value::Object(Map::new()));
                    if let Value::Object(map) = per_symbol {
                        map.insert(duration_ns.to_string(), change.to_json());
                    }
                }
                if !klines.is_empty() {
                    diff.insert("klines".to_string(), Value::Object(klines));
                }
            }
            NodeEvent::Trading(trading) => {
                if self.subscriptions.topics.contains(&WsTopic::Account) {
                    let current = trading.account_json();
                    if self.last.account.as_ref() != Some(&current) {
                        self.last.account = Some(current.clone());
                        diff.insert("account".to_string(), current);
                    }
                }
                if self.subscriptions.topics.contains(&WsTopic::Orders) {
                    entity_diff(
                        trading.orders_json(),
                        &mut self.last.orders,
                        "orders",
                        &mut diff,
                    );
                }
                if self.subscriptions.topics.contains(&WsTopic::Trades) {
                    entity_diff(
                        trading.trades_json(),
                        &mut self.last.trades,
                        "trades",
                        &mut diff,
                    );
                }
                if self.subscriptions.topics.contains(&WsTopic::Positions) {
                    entity_diff(
                        trading.positions_json(false),
                        &mut self.last.positions,
                        "positions",
                        &mut diff,
                    );
                }
            }
        }
        if diff.is_empty() {
            return true;
        }
        self.seq = self.seq.saturating_add(1);
        let value = json!({
            "type": "diff",
            "seq": self.seq,
            "timestamp_ns": now_ns(),
            "data": diff,
        });
        self.send_value(&value).await
    }
}

fn message_len(message: &Message) -> usize {
    match message {
        Message::Text(text) => text.len(),
        Message::Binary(bytes) => bytes.len(),
        Message::Ping(bytes) | Message::Pong(bytes) => bytes.len(),
        Message::Close(_) => 0,
    }
}

fn parse_strings(value: Option<&Value>, filter_empty: bool) -> Vec<String> {
    value
        .and_then(Value::as_array)
        .map(|items| {
            items
                .iter()
                .filter_map(Value::as_str)
                .filter(|symbol| !filter_empty || !symbol.is_empty())
                .map(ToString::to_string)
                .collect()
        })
        .unwrap_or_default()
}

fn parse_klines(value: Option<&Value>, default_width: bool) -> Vec<KlineRequest> {
    let mut out = Vec::new();
    let Some(items) = value.and_then(Value::as_array) else {
        return out;
    };
    for item in items {
        let Some(item) = item.as_object() else {
            continue;
        };
        let symbol = item.get("symbol").and_then(Value::as_str).unwrap_or("");
        let duration_ns = item.get("duration_ns").and_then(Value::as_i64).unwrap_or(0);
        if symbol.is_empty() || duration_ns <= 0 {
            continue;
        }
        let mut view_width = if default_width {
            item.get("view_width")
                .and_then(Value::as_i64)
                .unwrap_or(200) as i32
        } else {
            200
        };
        if view_width <= 0 {
            view_width = 200;
        }
        out.push(KlineRequest {
            symbol: symbol.to_string(),
            duration_ns,
            view_width,
        });
    }
    out
}

fn parse_topics(value: Option<&Value>) -> Vec<WsTopic> {
    value
        .and_then(Value::as_array)
        .map(|items| {
            items
                .iter()
                .filter_map(Value::as_str)
                .filter(|topic| !topic.is_empty())
                .map(WsTopic::from)
                .collect()
        })
        .unwrap_or_default()
}

fn kline_echo_value(kline: &KlineRequest) -> Value {
    json!({
        "symbol": kline.symbol,
        "duration_ns": kline.duration_ns,
        "view_width": kline.view_width,
    })
}

fn entity_map(value: Option<&Value>) -> BTreeMap<String, Value> {
    let mut out = BTreeMap::new();
    if let Some(Value::Object(map)) = value {
        for (id, entity) in map {
            out.insert(id.clone(), entity.clone());
        }
    }
    out
}

fn entity_diff(
    current: Value,
    last: &mut BTreeMap<String, Value>,
    key: &str,
    diff: &mut Map<String, Value>,
) {
    let Value::Object(current) = current else {
        return;
    };
    let mut changed = Map::new();
    for (id, entity) in &current {
        if last.get(id) != Some(entity) {
            last.insert(id.clone(), entity.clone());
            changed.insert(id.clone(), entity.clone());
        }
    }
    // Report removed entities as null so clients can delete local entries.
    for id in last.keys() {
        if !current.contains_key(id) {
            changed.insert(id.clone(), Value::Null);
        }
    }
    last.retain(|id, _| current.contains_key(id));
    if !changed.is_empty() {
        diff.insert(key.to_string(), Value::Object(changed));
    }
}
