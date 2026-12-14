//! TQ historical kline page fetcher shared by archive jobs.

use std::collections::BTreeMap;
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use serde_json::{Value, json};

use crate::endpoint::{default_tq_host, default_tq_path, default_tq_port};
use crate::protocol::{TqMessage, TqRequest};
use crate::ws::TqWs;

const MAX_HISTORY_LOOPS: usize = 256;
const PAGE_TIMEOUT: Duration = Duration::from_secs(30);

#[derive(Debug, Clone)]
pub struct HistoryOptions {
    pub host: String,
    pub port: u16,
    pub path: String,
    pub proxies: Vec<String>,
}

impl Default for HistoryOptions {
    fn default() -> Self {
        Self {
            host: default_tq_host(),
            port: default_tq_port().parse().unwrap_or(443),
            path: default_tq_path(),
            proxies: Vec::new(),
        }
    }
}

/// Reusable TQ history client. The WebSocket connection is kept across pages
/// and transparently dropped on any error so the next page reconnects cleanly.
pub struct HistoryClient {
    options: HistoryOptions,
    ws: Option<TqWs>,
}

impl HistoryClient {
    pub fn new(options: HistoryOptions) -> Self {
        Self { options, ws: None }
    }

    pub async fn fetch_page(
        &mut self,
        proxy: Option<&str>,
        symbol: &str,
        duration_ns: i64,
        before_ns: i64,
        limit: usize,
    ) -> Result<Vec<Value>, String> {
        if symbol.is_empty() || duration_ns <= 0 || before_ns <= 0 || limit == 0 {
            return Err("invalid kline history request".to_string());
        }
        if self.ws.is_none() {
            match TqWs::connect_with_proxy(
                &self.options.host,
                self.options.port,
                &self.options.path,
                None,
                proxy,
            )
            .await
            {
                Ok(ws) => self.ws = Some(ws),
                Err(error) => return Err(error),
            }
        }
        let ws = self.ws.as_mut().expect("history ws");
        match tokio::time::timeout(
            PAGE_TIMEOUT,
            fetch_page_on(ws, symbol, duration_ns, before_ns, limit),
        )
        .await
        {
            Ok(Ok(bars)) => Ok(bars),
            Ok(Err(error)) => {
                self.ws = None;
                Err(error)
            }
            Err(_) => {
                self.ws = None;
                Err(format!(
                    "history page timed out for {symbol} duration_ns={duration_ns}"
                ))
            }
        }
    }

    pub fn disconnect(&mut self) {
        self.ws = None;
    }
}

/// Fetch one backward page of kline history using a fresh connection.
///
/// The returned bars are sorted ascending by `datetime` and strictly earlier
/// than `before_ns`. A page is only returned after the server has signalled
/// `mdhis_more_data = false`; hitting the message budget returns an error
/// instead of silently returning a partial page that could be mistaken for the
/// end of history.
pub async fn fetch_page(
    options: &HistoryOptions,
    proxy: Option<&str>,
    symbol: &str,
    duration_ns: i64,
    before_ns: i64,
    limit: usize,
) -> Result<Vec<Value>, String> {
    let mut client = HistoryClient::new(options.clone());
    client
        .fetch_page(proxy, symbol, duration_ns, before_ns, limit)
        .await
}

async fn fetch_page_on(
    ws: &mut TqWs,
    symbol: &str,
    duration_ns: i64,
    before_ns: i64,
    limit: usize,
) -> Result<Vec<Value>, String> {
    let view_width = limit.clamp(200, 2000) as i64;
    let chart_id = next_chart_id();
    ws.send_request(&TqRequest::SetChart {
        chart_id,
        ins_list: symbol.to_string(),
        duration: duration_ns,
        view_width,
        focus_datetime: Some(before_ns),
        focus_position: Some(view_width),
    })
    .await?;
    ws.send_request(&TqRequest::PeekMessage).await?;

    let mut bars = BTreeMap::<i64, Value>::new();
    let mut more_data = true;
    let mut settled = false;
    for _ in 0..MAX_HISTORY_LOOPS {
        let message = ws.recv_message().await?;
        if let TqMessage::RtnData { data } = message {
            for patch in data {
                if let Some(more) = patch.get("mdhis_more_data").and_then(Value::as_bool) {
                    more_data = more;
                }
                if let Some(symbols) = patch.get("klines").and_then(Value::as_object) {
                    for (patch_symbol, durations) in symbols {
                        if patch_symbol != symbol {
                            continue;
                        }
                        let Some(durations) = durations.as_object() else {
                            continue;
                        };
                        for (duration, payload) in durations {
                            if duration.parse::<i64>().ok() != Some(duration_ns) {
                                continue;
                            }
                            let Some(rows) = payload.get("data").and_then(Value::as_object) else {
                                continue;
                            };
                            for row in rows.values() {
                                let bar = history_bar(row);
                                if let Some(datetime) = bar.get("datetime").and_then(Value::as_i64)
                                    && datetime > 0
                                    && datetime < before_ns
                                {
                                    bars.insert(datetime, bar);
                                }
                            }
                        }
                    }
                }
            }
        }
        if !more_data {
            settled = true;
            break;
        }
        ws.send_request(&TqRequest::PeekMessage).await?;
    }
    if !settled {
        return Err(format!(
            "history page did not settle after {MAX_HISTORY_LOOPS} messages for {symbol}"
        ));
    }
    Ok(bars.into_values().collect())
}

fn next_chart_id() -> String {
    static SEQ: AtomicU64 = AtomicU64::new(0);
    let sequence = SEQ.fetch_add(1, Ordering::Relaxed);
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_nanos() as u64)
        .unwrap_or(0);
    format!("{now:016x}{sequence:016x}")
}

fn history_bar(value: &Value) -> Value {
    let number = |key: &str| {
        value
            .get(key)
            .and_then(Value::as_f64)
            .filter(|value| value.is_finite())
            .map(|value| json!(value))
            .unwrap_or(Value::Null)
    };
    let integer = |key: &str| value.get(key).and_then(Value::as_u64).unwrap_or(0);
    json!({
        "datetime": value.get("datetime").and_then(Value::as_i64).unwrap_or(0),
        "open": number("open"),
        "high": number("high"),
        "low": number("low"),
        "close": number("close"),
        "volume": integer("volume"),
        "open_oi": integer("open_oi"),
        "close_oi": integer("close_oi"),
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn default_endpoint_uses_shared_openmd_host() {
        let options = HistoryOptions::default();
        assert_eq!(options.host, "openmd.shinnytech.com");
        assert_eq!(options.port, 443);
    }

    #[test]
    fn history_bar_filters_non_finite_prices() {
        let bar = history_bar(&json!({
            "datetime": 123,
            "open": 1.5,
            "high": "bad",
            "low": null,
            "close": 2.5,
            "volume": 7
        }));
        assert_eq!(bar["datetime"], 123);
        assert_eq!(bar["open"], 1.5);
        assert_eq!(bar["high"], Value::Null);
        assert_eq!(bar["volume"], 7);
    }

    #[test]
    fn chart_ids_are_unique() {
        assert_ne!(next_chart_id(), next_chart_id());
    }
}
