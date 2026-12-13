use std::collections::{BTreeMap, BTreeSet, HashMap};
use std::time::Duration;

use axum::extract::ws::{Message, WebSocket};
use serde_json::{Map, Value, json};
use tokio::sync::broadcast;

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
    quotes: BTreeMap<String, Value>,
    klines: BTreeMap<(String, i64), Value>,
    account: Option<Value>,
    orders: BTreeMap<String, Value>,
    trades: BTreeMap<String, Value>,
    positions: BTreeMap<String, Value>,
}

pub async fn handle_ws(actor: ActorHandle, mut socket: WebSocket, query: HashMap<String, String>) {
    let accepted = actor.ws_join().await.unwrap_or(false);
    if !accepted {
        tracing::warn!("websocket client rejected: max_clients reached");
        let _ = send_value(
            &mut socket,
            false,
            &json!({"type": "error", "error": "too many websocket clients"}),
        )
        .await;
        return;
    }
    let settings = actor.settings();
    let binary = query
        .get("encoding")
        .map(|value| value.eq_ignore_ascii_case("msgpack"))
        .unwrap_or(settings.ws_binary);
    let welcome = json!({
        "type": "welcome",
        "protocol": 1,
        "heartbeat_interval_ms": settings.heartbeat_interval_ms,
        "encoding": if binary { "msgpack" } else { "json" },
    });
    if !send_value(&mut socket, binary, &welcome).await {
        actor.ws_leave().await.ok();
        return;
    }

    tracing::info!(
        encoding = if binary { "msgpack" } else { "json" },
        "websocket client connected"
    );
    let mut events = actor.subscribe_events();
    let mut subscriptions = WsSubscriptions::default();
    let mut last = LastSent::default();
    let heartbeat_period = Duration::from_millis(settings.heartbeat_interval_ms.max(1) as u64);
    let mut heartbeat = tokio::time::interval_at(
        tokio::time::Instant::now() + heartbeat_period,
        heartbeat_period,
    );
    heartbeat.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
    let mut seq = 0u64;
    let mut dropped = 0usize;

    loop {
        tokio::select! {
            message = socket.recv() => {
                match message {
                    Some(Ok(Message::Text(text))) => {
                        let value = serde_json::from_str::<Value>(text.as_str());
                        match value {
                            Ok(value) => {
                                if !handle_client_value(
                                    &actor,
                                    &mut socket,
                                    binary,
                                    &mut subscriptions,
                                    &mut last,
                                    value,
                                ).await {
                                    break;
                                }
                            }
                            Err(_) => {
                                if !send_value(&mut socket, binary, &json!({"type": "error", "error": "invalid json"})).await {
                                    break;
                                }
                            }
                        }
                    }
                    Some(Ok(Message::Binary(bytes))) => {
                        match tqsdk_ipc::msgpack::decode(&bytes) {
                            Ok(value) => {
                                if !handle_client_value(
                                    &actor,
                                    &mut socket,
                                    binary,
                                    &mut subscriptions,
                                    &mut last,
                                    value,
                                ).await {
                                    break;
                                }
                            }
                            Err(_) => {
                                if !send_value(&mut socket, binary, &json!({"type": "error", "error": "invalid msgpack"})).await {
                                    break;
                                }
                            }
                        }
                    }
                    Some(Ok(Message::Ping(_))) | Some(Ok(Message::Pong(_))) => {}
                    Some(Ok(Message::Close(_))) | None => break,
                    Some(Err(_)) => break,
                }
            }
            event = events.recv() => {
                match event {
                    Ok(event) => {
                        seq = seq.saturating_add(1);
                        if !send_event(&mut socket, binary, &subscriptions, &mut last, seq, event).await {
                            break;
                        }
                    }
                    Err(broadcast::error::RecvError::Lagged(skipped)) => {
                        dropped = dropped.saturating_add(skipped as usize);
                        actor.ws_drop().await.ok();
                        if settings.slow_consumer_close_after > 0
                            && dropped >= settings.slow_consumer_close_after
                        {
                            actor.ws_slow_close().await.ok();
                            break;
                        }
                        if !send_snapshot(&actor, &mut socket, binary, &subscriptions, &mut last).await {
                            break;
                        }
                    }
                    Err(broadcast::error::RecvError::Closed) => break,
                }
            }
            _ = heartbeat.tick() => {
                if socket.send(Message::Ping(Vec::new().into())).await.is_err() {
                    break;
                }
            }
        }
    }

    let symbols: Vec<String> = subscriptions.symbols.iter().cloned().collect();
    let klines: Vec<(String, i64)> = subscriptions.klines.keys().cloned().collect();
    if !symbols.is_empty() || !klines.is_empty() {
        actor.ws_remove(symbols, klines).await.ok();
    }
    actor.ws_leave().await.ok();
    tracing::info!("websocket client disconnected");
}

async fn send_value(socket: &mut WebSocket, binary: bool, value: &Value) -> bool {
    let message = if binary {
        Message::Binary(tqsdk_ipc::msgpack::encode(value).into())
    } else {
        match serde_json::to_string(value) {
            Ok(text) => Message::Text(text.into()),
            Err(_) => return false,
        }
    };
    socket.send(message).await.is_ok()
}

async fn send_snapshot(
    actor: &ActorHandle,
    socket: &mut WebSocket,
    binary: bool,
    subscriptions: &WsSubscriptions,
    last: &mut LastSent,
) -> bool {
    let request = SnapshotRequest {
        symbols: subscriptions.symbols.iter().cloned().collect(),
        klines: subscriptions.klines.keys().cloned().collect(),
        topics: subscriptions.topics.iter().cloned().collect(),
    };
    let data = match actor.snapshot(request).await {
        Ok(data) => data,
        Err(_) => return false,
    };
    if let Value::Object(object) = &data {
        if let Some(Value::Object(quotes)) = object.get("quotes") {
            for (symbol, quote) in quotes {
                last.quotes.insert(symbol.clone(), quote.clone());
            }
        }
        if let Some(Value::Object(klines)) = object.get("klines") {
            for (symbol, durations) in klines {
                if let Value::Object(durations) = durations {
                    for (duration, node) in durations {
                        if let Ok(duration_ns) = duration.parse::<i64>() {
                            last.klines
                                .insert((symbol.clone(), duration_ns), node.clone());
                        }
                    }
                }
            }
        }
        last.account = object.get("account").cloned();
        store_entity_map(object.get("orders"), &mut last.orders);
        store_entity_map(object.get("trades"), &mut last.trades);
        store_entity_map(object.get("positions"), &mut last.positions);
    }
    send_value(socket, binary, &json!({"type": "snapshot", "data": data})).await
}

fn store_entity_map(value: Option<&Value>, target: &mut BTreeMap<String, Value>) {
    if let Some(Value::Object(map)) = value {
        for (id, entity) in map {
            target.insert(id.clone(), entity.clone());
        }
    }
}

async fn handle_client_value(
    actor: &ActorHandle,
    socket: &mut WebSocket,
    binary: bool,
    subscriptions: &mut WsSubscriptions,
    last: &mut LastSent,
    value: Value,
) -> bool {
    let Some(object) = value.as_object() else {
        return send_value(
            socket,
            binary,
            &json!({"type": "error", "error": "client message must be a JSON object"}),
        )
        .await;
    };
    let Some(op) = object.get("op").and_then(Value::as_str) else {
        return send_value(
            socket,
            binary,
            &json!({"type": "error", "error": "missing op"}),
        )
        .await;
    };
    match op {
        "ping" => send_value(socket, binary, &json!({"type": "pong"})).await,
        "subscribe" => {
            let symbols: Vec<String> = object
                .get("symbols")
                .and_then(Value::as_array)
                .map(|items| {
                    items
                        .iter()
                        .filter_map(Value::as_str)
                        .filter(|symbol| !symbol.is_empty())
                        .map(ToString::to_string)
                        .collect()
                })
                .unwrap_or_default();
            let mut symbols = symbols;
            symbols.sort();
            symbols.dedup();
            let mut klines = Vec::new();
            let mut kline_echo = Vec::new();
            if let Some(items) = object.get("klines").and_then(Value::as_array) {
                for item in items {
                    let Some(item) = item.as_object() else {
                        continue;
                    };
                    let symbol = item.get("symbol").and_then(Value::as_str).unwrap_or("");
                    let duration_ns = item.get("duration_ns").and_then(Value::as_i64).unwrap_or(0);
                    if symbol.is_empty() || duration_ns <= 0 {
                        continue;
                    }
                    let mut view_width = item
                        .get("view_width")
                        .and_then(Value::as_i64)
                        .unwrap_or(200) as i32;
                    if view_width <= 0 {
                        view_width = 200;
                    }
                    klines.push((symbol.to_string(), duration_ns, view_width));
                    kline_echo.push(json!({
                        "symbol": symbol,
                        "duration_ns": duration_ns,
                        "view_width": view_width,
                    }));
                }
            }
            for symbol in &symbols {
                subscriptions.symbols.insert(symbol.clone());
            }
            for (symbol, duration_ns, view_width) in &klines {
                subscriptions
                    .klines
                    .insert((symbol.clone(), *duration_ns), *view_width);
            }
            if !symbols.is_empty() || !klines.is_empty() {
                tracing::debug!(
                    symbols = symbols.len(),
                    klines = klines.len(),
                    "ws subscribe"
                );
                actor.ws_add(symbols.clone(), klines.clone()).await.ok();
            }
            let mut topics: Vec<WsTopic> = object
                .get("topics")
                .and_then(Value::as_array)
                .map(|items| {
                    items
                        .iter()
                        .filter_map(Value::as_str)
                        .filter(|topic| !topic.is_empty())
                        .map(WsTopic::from)
                        .collect()
                })
                .unwrap_or_default();
            topics.sort();
            topics.dedup();
            kline_echo.sort_by(|left, right| {
                let left_symbol = left.get("symbol").and_then(Value::as_str).unwrap_or("");
                let right_symbol = right.get("symbol").and_then(Value::as_str).unwrap_or("");
                left_symbol.cmp(right_symbol).then_with(|| {
                    let left_duration =
                        left.get("duration_ns").and_then(Value::as_i64).unwrap_or(0);
                    let right_duration = right
                        .get("duration_ns")
                        .and_then(Value::as_i64)
                        .unwrap_or(0);
                    left_duration.cmp(&right_duration)
                })
            });
            subscriptions.topics = topics.iter().cloned().collect();
            let subscribed = json!({
                "type": "subscribed",
                "symbols": symbols,
                "klines": kline_echo,
                "topics": topics.iter().map(WsTopic::as_str).collect::<Vec<_>>(),
            });
            if !send_value(socket, binary, &subscribed).await {
                return false;
            }
            send_snapshot(actor, socket, binary, subscriptions, last).await
        }
        "unsubscribe" => {
            let symbols: Vec<String> = object
                .get("symbols")
                .and_then(Value::as_array)
                .map(|items| {
                    items
                        .iter()
                        .filter_map(Value::as_str)
                        .map(ToString::to_string)
                        .collect()
                })
                .unwrap_or_default();
            let mut klines = Vec::new();
            let mut kline_echo = Vec::new();
            if let Some(items) = object.get("klines").and_then(Value::as_array) {
                for item in items {
                    let Some(item) = item.as_object() else {
                        continue;
                    };
                    let symbol = item.get("symbol").and_then(Value::as_str).unwrap_or("");
                    let duration_ns = item.get("duration_ns").and_then(Value::as_i64).unwrap_or(0);
                    if symbol.is_empty() || duration_ns <= 0 {
                        continue;
                    }
                    klines.push((symbol.to_string(), duration_ns));
                    kline_echo.push(json!({
                        "symbol": symbol,
                        "duration_ns": duration_ns,
                    }));
                }
            }
            for symbol in &symbols {
                subscriptions.symbols.remove(symbol);
                last.quotes.remove(symbol);
            }
            for key in &klines {
                subscriptions.klines.remove(key);
                last.klines.remove(key);
            }
            if !symbols.is_empty() || !klines.is_empty() {
                tracing::debug!(
                    symbols = symbols.len(),
                    klines = klines.len(),
                    "ws unsubscribe"
                );
                actor.ws_remove(symbols.clone(), klines.clone()).await.ok();
            }
            send_value(
                socket,
                binary,
                &json!({"type": "unsubscribed", "symbols": symbols, "klines": kline_echo}),
            )
            .await
        }
        "" => {
            send_value(
                socket,
                binary,
                &json!({"type": "error", "error": "missing op"}),
            )
            .await
        }
        unknown => {
            send_value(
                socket,
                binary,
                &json!({"type": "error", "error": format!("unknown op: {unknown}")}),
            )
            .await
        }
    }
}

async fn send_event(
    socket: &mut WebSocket,
    binary: bool,
    subscriptions: &WsSubscriptions,
    last: &mut LastSent,
    seq: u64,
    event: std::sync::Arc<NodeEvent>,
) -> bool {
    let mut diff = Map::new();
    match event.as_ref() {
        NodeEvent::Market(delta) => {
            let mut quotes = Map::new();
            for (symbol, quote) in &delta.quotes {
                if !subscriptions.symbols.contains(symbol) {
                    continue;
                }
                let current = quote.full_json();
                let Some(previous) = last.quotes.get(symbol) else {
                    last.quotes.insert(symbol.clone(), current);
                    continue;
                };
                let changed = changed_quote_fields(previous, &current);
                if !changed.is_empty() {
                    quotes.insert(symbol.clone(), Value::Object(changed));
                    last.quotes.insert(symbol.clone(), current);
                }
            }
            if !quotes.is_empty() {
                diff.insert("quotes".to_string(), Value::Object(quotes));
            }
            let mut klines = Map::new();
            for ((symbol, duration_ns), stream) in &delta.klines {
                let key = (symbol.clone(), *duration_ns);
                if !subscriptions.klines.contains_key(&key) {
                    continue;
                }
                let current = stream.snapshot_json();
                let Some(previous) = last.klines.get(&key) else {
                    last.klines.insert(key, current);
                    continue;
                };
                let reset = kline_front(previous) != kline_front(&current)
                    || kline_len(&current) < kline_len(previous);
                let changed = reset || kline_last(previous) != kline_last(&current);
                if !changed {
                    continue;
                }
                let per_symbol = klines
                    .entry(symbol.clone())
                    .or_insert_with(|| Value::Object(Map::new()));
                if let Value::Object(map) = per_symbol {
                    map.insert(duration_ns.to_string(), stream.diff_json(reset));
                }
                last.klines.insert(key, current);
            }
            if !klines.is_empty() {
                diff.insert("klines".to_string(), Value::Object(klines));
            }
        }
        NodeEvent::Trading(trading) => {
            if subscriptions.topics.contains(&WsTopic::Account) {
                let current = trading.account_json();
                if last.account.as_ref() != Some(&current) {
                    last.account = Some(current.clone());
                    diff.insert("account".to_string(), current);
                }
            }
            if subscriptions.topics.contains(&WsTopic::Orders) {
                entity_diff(trading.orders_json(), &mut last.orders, "orders", &mut diff);
            }
            if subscriptions.topics.contains(&WsTopic::Trades) {
                entity_diff(trading.trades_json(), &mut last.trades, "trades", &mut diff);
            }
            if subscriptions.topics.contains(&WsTopic::Positions) {
                entity_diff(
                    trading.positions_json(false),
                    &mut last.positions,
                    "positions",
                    &mut diff,
                );
            }
        }
    }
    if diff.is_empty() {
        return true;
    }
    let value = json!({
        "type": "diff",
        "seq": seq,
        "timestamp_ns": now_ns(),
        "data": diff,
    });
    send_value(socket, binary, &value).await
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
    for (id, entity) in current {
        if last.get(&id) != Some(&entity) {
            last.insert(id.clone(), entity.clone());
            changed.insert(id, entity);
        }
    }
    if !changed.is_empty() {
        diff.insert(key.to_string(), Value::Object(changed));
    }
}

fn changed_quote_fields(previous: &Value, current: &Value) -> Map<String, Value> {
    let mut changed = Map::new();
    let (Some(previous), Some(current)) = (previous.as_object(), current.as_object()) else {
        return changed;
    };
    for (key, value) in current {
        if key == "instrument_id" {
            continue;
        }
        if previous.get(key) != Some(value) {
            changed.insert(key.clone(), value.clone());
        }
    }
    changed
}

fn kline_len(value: &Value) -> usize {
    value
        .get("bars")
        .and_then(Value::as_array)
        .map_or(0, Vec::len)
}

fn kline_front(value: &Value) -> Option<i64> {
    value
        .get("bars")
        .and_then(Value::as_array)
        .and_then(|bars| bars.first())
        .and_then(|bar| bar.get("datetime"))
        .and_then(Value::as_i64)
}

fn kline_last(value: &Value) -> Option<&Value> {
    value
        .get("bars")
        .and_then(Value::as_array)
        .and_then(|bars| bars.last())
}
