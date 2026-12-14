use std::collections::BTreeMap;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::time::Duration;

use serde_json::{Value, json};
use tokio::sync::watch;
use tokio::task::JoinHandle;
use tqsdk_tq::normalize::drop_level;
use tqsdk_tq::protocol::{TqMessage, TqRequest};
use tqsdk_tq::ws::TqWs;

use crate::db::ArchiveDb;
use crate::{ArchiveFile, TqSection};

const TICK_IDLE_TIMEOUT: Duration = Duration::from_secs(300);
const STOP_TIMEOUT: Duration = Duration::from_secs(10);

#[derive(Default)]
struct TickRuntime {
    generation: u64,
    stop: Option<watch::Sender<bool>>,
    join: Option<JoinHandle<()>>,
}

#[derive(Clone, Default)]
pub struct TickService {
    inner: Arc<std::sync::Mutex<TickRuntime>>,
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

    pub async fn stop(&self) {
        self.running.store(false, Ordering::Relaxed);
        self.symbols.store(0, Ordering::Relaxed);
        let (stop, mut join) = {
            let mut runtime = self
                .inner
                .lock()
                .unwrap_or_else(|poisoned| poisoned.into_inner());
            let stop = runtime.stop.take();
            let join = runtime.join.take();
            (stop, join)
        };
        if let Some(stop) = stop {
            let _ = stop.send(true);
        }
        if let Some(handle) = join.as_mut()
            && tokio::time::timeout(STOP_TIMEOUT, &mut *handle)
                .await
                .is_err()
        {
            handle.abort();
            let _ = handle.await;
        }
        tracing::info!("tick collector stopped");
    }

    pub fn start(&self, config: ArchiveFile, db: ArchiveDb) -> Result<(), String> {
        if self.running.load(Ordering::Relaxed) {
            return Ok(());
        }
        if config.archive.ticks_dir.as_os_str().is_empty() {
            return Err("ticks_dir is not configured".to_string());
        }
        let symbols = crate::resolve_universe(&config.archive)?;
        if symbols.is_empty() {
            self.running.store(false, Ordering::Relaxed);
            self.symbols.store(0, Ordering::Relaxed);
            return Err("archive.universe.symbols is empty; tick collection needs symbols".into());
        }
        let mut runtime = self
            .inner
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        if self.running.load(Ordering::Relaxed) {
            return Ok(());
        }
        if let Some(previous) = runtime.join.take() {
            previous.abort();
        }
        runtime.generation = runtime.generation.wrapping_add(1);
        let generation = runtime.generation;
        let (stop_tx, stop_rx) = watch::channel(false);
        let ticks_dir = config.archive.ticks_dir.clone();
        let interval = Duration::from_millis(config.archive.tick.flush_interval_ms.max(100));
        let batch_size = config.archive.tick.batch_size.max(1);
        let tq = config.archive.tq.clone();
        let running = self.running.clone();
        self.symbols.store(symbols.len(), Ordering::Relaxed);
        self.running.store(true, Ordering::Relaxed);
        tracing::info!(
            generation,
            symbols = symbols.len(),
            ticks_dir = %ticks_dir.display(),
            "tick collector starting"
        );
        let join = tokio::spawn(collect_loop(
            running, generation, symbols, tq, db, ticks_dir, interval, batch_size, stop_rx,
        ));
        runtime.stop = Some(stop_tx);
        runtime.join = Some(join);
        Ok(())
    }
}

#[allow(clippy::too_many_arguments)]
async fn collect_loop(
    _running: Arc<AtomicBool>,
    generation: u64,
    symbols: Vec<String>,
    tq: TqSection,
    db: ArchiveDb,
    ticks_dir: std::path::PathBuf,
    flush_interval: Duration,
    batch_size: usize,
    mut stop_rx: watch::Receiver<bool>,
) {
    let port = tq.port.parse::<u16>().unwrap_or(443);
    let proxy = if tq.proxy.is_empty() {
        None
    } else {
        Some(tq.proxy.as_str())
    };
    let mut quotes: BTreeMap<String, Value> = BTreeMap::new();
    let mut buffer: Vec<Value> = Vec::new();
    loop {
        if *stop_rx.borrow() {
            break;
        }
        let connected = tokio::select! {
            biased;
            _ = stop_rx.changed() => None,
            result = TqWs::connect_with_proxy(&tq.host, port, &tq.path, None, proxy) => Some(result),
        };
        let mut ws = match connected {
            None => break,
            Some(Ok(ws)) => ws,
            Some(Err(error)) => {
                tracing::warn!(generation, %error, "tick collector connect failed");
                let stopping = tokio::select! {
                    biased;
                    _ = stop_rx.changed() => true,
                    _ = tokio::time::sleep(Duration::from_secs(2)) => false,
                };
                if stopping {
                    break;
                }
                continue;
            }
        };
        tracing::info!(
            generation,
            host = %tq.host,
            symbols = symbols.len(),
            "tick collector connected"
        );
        if let Err(error) = ws
            .send_request(&TqRequest::SubscribeQuote {
                ins_list: symbols.join(","),
            })
            .await
        {
            tracing::warn!(generation, %error, "tick collector subscribe failed");
            continue;
        }
        let _ = ws.send_request(&TqRequest::PeekMessage).await;
        let mut flush_tick = tokio::time::interval(flush_interval);
        flush_tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
        let mut reconnect = false;
        loop {
            if *stop_rx.borrow() {
                break;
            }
            tokio::select! {
                biased;
                _ = stop_rx.changed() => {
                    break;
                }
                message = tokio::time::timeout(TICK_IDLE_TIMEOUT, ws.recv_message()) => {
                    let message = match message {
                        Ok(message) => message,
                        Err(_) => {
                            tracing::warn!(
                                generation,
                                timeout_secs = TICK_IDLE_TIMEOUT.as_secs(),
                                "tick collector idle timeout; reconnecting"
                            );
                            reconnect = true;
                            break;
                        }
                    };
                    match message {
                        Ok(TqMessage::RtnData { data }) => {
                            for patch in data {
                                let Some(patch_quotes) =
                                    patch.get("quotes").and_then(Value::as_object)
                                else {
                                    continue;
                                };
                                for (symbol, fields) in patch_quotes {
                                    let Some(fields) = fields.as_object() else {
                                        continue;
                                    };
                                    let quote = quotes
                                        .entry(symbol.clone())
                                        .or_insert_with(|| json!({}));
                                    if let Value::Object(quote) = quote {
                                        for (key, value) in fields {
                                            if !drop_level(key) {
                                                quote.insert(key.clone(), value.clone());
                                            }
                                        }
                                        if quote.get("last_price").is_some() {
                                            buffer.push(quote_to_tick(symbol, quote));
                                        }
                                    }
                                }
                            }
                            if let Err(error) = ws.send_request(&TqRequest::PeekMessage).await {
                                tracing::warn!(generation, %error, "tick collector peek failed");
                                reconnect = true;
                                break;
                            }
                        }
                        Ok(_) => {
                            if let Err(error) = ws.send_request(&TqRequest::PeekMessage).await {
                                tracing::warn!(generation, %error, "tick collector peek failed");
                                reconnect = true;
                                break;
                            }
                        }
                        Err(error) => {
                            tracing::warn!(generation, %error, "tick collector disconnected");
                            reconnect = true;
                            break;
                        }
                    }
                }
                _ = flush_tick.tick() => {
                    flush_buffer(&db, &ticks_dir, &mut buffer, generation).await;
                }
            }
            if buffer.len() >= batch_size {
                flush_buffer(&db, &ticks_dir, &mut buffer, generation).await;
            }
        }
        flush_buffer(&db, &ticks_dir, &mut buffer, generation).await;
        if *stop_rx.borrow() {
            break;
        }
        if reconnect {
            let stopping = tokio::select! {
                biased;
                _ = stop_rx.changed() => true,
                _ = tokio::time::sleep(Duration::from_secs(1)) => false,
            };
            if stopping {
                break;
            }
        }
    }
    flush_buffer(&db, &ticks_dir, &mut buffer, generation).await;
    tracing::info!(generation, "tick collector task exited");
}

async fn flush_buffer(
    db: &ArchiveDb,
    ticks_dir: &std::path::Path,
    buffer: &mut Vec<Value>,
    generation: u64,
) {
    if buffer.is_empty() {
        return;
    }
    let batch = std::mem::take(buffer);
    let db = db.clone();
    let dir = ticks_dir.to_path_buf();
    match tokio::task::spawn_blocking(move || db.write_ticks_json(&dir, &batch)).await {
        Ok(Ok((accepted, files))) => {
            tracing::debug!(generation, accepted, files, "tick batch flushed");
        }
        Ok(Err(error)) => tracing::warn!(generation, %error, "tick batch write failed"),
        Err(error) => tracing::warn!(generation, %error, "tick batch task failed"),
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
