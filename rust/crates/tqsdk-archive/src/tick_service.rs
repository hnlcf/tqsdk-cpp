use std::collections::BTreeMap;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::time::Duration;

use serde_json::{Value, json};
use tqsdk_gateway::tq_protocol::{TqMessage, TqRequest};
use tqsdk_gateway::tq_ws::TqWs;

use crate::db::ArchiveDb;
use crate::{ArchiveFile, TqSection};

const TICK_IDLE_TIMEOUT: Duration = Duration::from_secs(300);

#[derive(Clone, Default)]
pub struct TickService {
    running: Arc<AtomicBool>,
    symbols: Arc<AtomicUsize>,
}

impl TickService {
    pub fn running(&self) -> bool {
        self.running.load(Ordering::Relaxed)
    }

    pub fn symbols(&self) -> usize {
        self.symbols.load(Ordering::Relaxed)
    }

    pub fn stop(&self) {
        if self.running.swap(false, Ordering::Relaxed) {
            tracing::info!("tick collector stopping");
        }
    }

    pub fn start(&self, config: ArchiveFile, db: ArchiveDb) -> Result<(), String> {
        if self.running.swap(true, Ordering::Relaxed) {
            return Ok(());
        }
        let symbols = crate::resolve_universe(&config.archive)?;
        if symbols.is_empty() {
            self.running.store(false, Ordering::Relaxed);
            self.symbols.store(0, Ordering::Relaxed);
            return Err("archive.universe.symbols is empty; tick collection needs symbols".into());
        }
        self.symbols.store(symbols.len(), Ordering::Relaxed);
        tracing::info!(
            symbols = symbols.len(),
            ticks_dir = %config.archive.ticks_dir.display(),
            "tick collector starting"
        );
        let ticks_dir = config.archive.ticks_dir.clone();
        let interval = Duration::from_millis(config.archive.tick.flush_interval_ms.max(100));
        let batch_size = config.archive.tick.batch_size.max(1);
        let tq = config.archive.tq.clone();
        let running = self.running.clone();
        tokio::spawn(async move {
            collect_loop(running, symbols, tq, db, ticks_dir, interval, batch_size).await;
        });
        Ok(())
    }
}

async fn collect_loop(
    running: Arc<AtomicBool>,
    symbols: Vec<String>,
    tq: TqSection,
    db: ArchiveDb,
    ticks_dir: std::path::PathBuf,
    flush_interval: Duration,
    batch_size: usize,
) {
    let port = tq.port.parse::<u16>().unwrap_or(443);
    let proxy = if tq.proxy.is_empty() {
        None
    } else {
        Some(tq.proxy.as_str())
    };
    let mut quotes: BTreeMap<String, Value> = BTreeMap::new();
    let mut buffer: Vec<Value> = Vec::new();
    while running.load(Ordering::Relaxed) {
        let mut ws = match TqWs::connect_with_proxy(&tq.host, port, &tq.path, None, proxy).await {
            Ok(ws) => ws,
            Err(error) => {
                tracing::warn!(%error, "tick collector connect failed");
                tokio::time::sleep(Duration::from_secs(2)).await;
                continue;
            }
        };
        tracing::info!(host = %tq.host, symbols = symbols.len(), "tick collector connected");
        let _ = ws
            .send_request(&TqRequest::SubscribeQuote {
                ins_list: symbols.join(","),
            })
            .await;
        let _ = ws.send_request(&TqRequest::PeekMessage).await;
        let mut flush_tick = tokio::time::interval(flush_interval);
        flush_tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
        loop {
            if !running.load(Ordering::Relaxed) {
                break;
            }
            tokio::select! {
                message = tokio::time::timeout(TICK_IDLE_TIMEOUT, ws.recv_message()) => {
                    let message = match message {
                        Ok(message) => message,
                        Err(_) => {
                            tracing::warn!(
                                timeout_secs = TICK_IDLE_TIMEOUT.as_secs(),
                                "tick collector idle timeout; reconnecting"
                            );
                            break;
                        }
                    };
                    match message {
                        Ok(TqMessage::RtnData { data }) => {
                            for patch in data {
                                let Some(patch_quotes) = patch.get("quotes").and_then(Value::as_object)
                                else {
                                    continue;
                                };
                                for (symbol, fields) in patch_quotes {
                                    let Some(fields) = fields.as_object() else {
                                        continue;
                                    };
                                    let quote = quotes.entry(symbol.clone()).or_insert_with(|| json!({}));
                                    if let Value::Object(quote) = quote {
                                        for (key, value) in fields {
                                            if !drop_level(key) {
                                                quote.insert(key.clone(), value.clone());
                                            }
                                        }
                                        if quote.get("last_price").is_some() {
                                            tracing::debug!(symbol = %symbol, "tick quote");
                                            buffer.push(quote_to_tick(symbol, quote));
                                        }
                                    }
                                }
                            }
                            let _ = ws.send_request(&TqRequest::PeekMessage).await;
                        }
                        Ok(_) => {
                            let _ = ws.send_request(&TqRequest::PeekMessage).await;
                        }
                        Err(error) => {
                            tracing::warn!(%error, "tick collector disconnected");
                            break;
                        }
                    }
                }
                _ = flush_tick.tick() => {
                    if !buffer.is_empty() {
                        let batch = std::mem::take(&mut buffer);
                        let db = db.clone();
                        let dir = ticks_dir.clone();
                        match tokio::task::spawn_blocking(move || db.write_ticks_json(&dir, &batch)).await {
                            Ok(Ok((accepted, files))) => {
                                tracing::debug!(accepted, files, "tick batch flushed");
                            }
                            Ok(Err(error)) => tracing::warn!(%error, "tick batch write failed"),
                            Err(error) => tracing::warn!(%error, "tick batch task failed"),
                        }
                    }
                }
            }
            if buffer.len() >= batch_size {
                let batch = std::mem::take(&mut buffer);
                let db = db.clone();
                let dir = ticks_dir.clone();
                match tokio::task::spawn_blocking(move || db.write_ticks_json(&dir, &batch)).await {
                    Ok(Ok((accepted, files))) => {
                        tracing::debug!(accepted, files, "tick batch flushed");
                    }
                    Ok(Err(error)) => tracing::warn!(%error, "tick batch write failed"),
                    Err(error) => tracing::warn!(%error, "tick batch task failed"),
                }
            }
        }
    }
}

fn quote_to_tick(symbol: &str, quote: &serde_json::Map<String, Value>) -> Value {
    let number = |key: &str| {
        quote
            .get(key)
            .and_then(Value::as_f64)
            .filter(|value| value.is_finite())
            .map(|value| json!(value))
            .unwrap_or(Value::Null)
    };
    let integer = |key: &str| quote.get(key).and_then(Value::as_u64).unwrap_or(0);
    let prices = |prefix: &str| {
        (1..=5)
            .map(|level| {
                quote
                    .get(&format!("{prefix}_price{level}"))
                    .and_then(Value::as_f64)
                    .filter(|value| value.is_finite())
                    .map(|value| json!(value))
                    .unwrap_or(Value::Null)
            })
            .collect::<Vec<_>>()
    };
    let volumes = |prefix: &str| {
        (1..=5)
            .map(|level| {
                quote
                    .get(&format!("{prefix}_volume{level}"))
                    .and_then(Value::as_u64)
                    .unwrap_or(0)
            })
            .collect::<Vec<_>>()
    };
    json!({
        "instrument_id": symbol,
        "datetime": quote.get("datetime").cloned().unwrap_or_else(|| json!("")),
        "last_price": number("last_price"),
        "highest": number("highest"),
        "lowest": number("lowest"),
        "open": number("open"),
        "close": number("close"),
        "pre_close": number("pre_close"),
        "pre_settlement": number("pre_settlement"),
        "average": number("average"),
        "turnover": number("turnover"),
        "open_interest": number("open_interest"),
        "volume": integer("volume"),
        "bid_price": prices("bid"),
        "ask_price": prices("ask"),
        "bid_volume": volumes("bid"),
        "ask_volume": volumes("ask"),
    })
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
