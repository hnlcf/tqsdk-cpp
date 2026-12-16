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
/// than `before_ns`. TQ sends an initial chart acknowledgement with
/// `mdhis_more_data = false` and an empty window before the requested page is
/// delivered, so we only settle once bars arrived, the chart reports ready, or
/// a full window repeats. An unsettled empty page is an error rather than a
/// false end-of-history marker.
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

struct HistoryPageCollector<'a> {
    symbol: &'a str,
    duration_ns: i64,
    before_ns: i64,
    view_width: usize,
    bars: BTreeMap<i64, Value>,
    more_data: bool,
    chart_ready: bool,
    ready_frames: u32,
    stale_peeks: u32,
    previous_collected: usize,
}

impl<'a> HistoryPageCollector<'a> {
    fn new(symbol: &'a str, duration_ns: i64, before_ns: i64, view_width: usize) -> Self {
        Self {
            symbol,
            duration_ns,
            before_ns,
            view_width,
            bars: BTreeMap::new(),
            more_data: true,
            chart_ready: false,
            ready_frames: 0,
            stale_peeks: 0,
            previous_collected: 0,
        }
    }

    fn apply_frame(&mut self, data: &[Value], chart_id: &str) -> bool {
        let duration_key = self.duration_ns.to_string();
        for patch in data {
            let Some(patch) = patch.as_object() else {
                continue;
            };
            if let Some(more) = patch.get("mdhis_more_data").and_then(Value::as_bool) {
                self.more_data = more;
            }
            if let Some(chart) = patch
                .get("charts")
                .and_then(Value::as_object)
                .and_then(|charts| charts.get(chart_id))
                .and_then(Value::as_object)
            {
                if let Some(ready) = chart.get("ready").and_then(Value::as_bool) {
                    self.chart_ready = ready;
                }
                if let Some(more) = chart.get("more_data").and_then(Value::as_bool) {
                    self.more_data = more;
                }
                if let Some(state) = chart.get("state").and_then(Value::as_object) {
                    if let Some(ready) = state.get("ready").and_then(Value::as_bool) {
                        self.chart_ready = ready;
                    }
                    if let Some(more) = state.get("more_data").and_then(Value::as_bool) {
                        self.more_data = more;
                    }
                }
            }
            let Some(rows) = patch
                .get("klines")
                .and_then(Value::as_object)
                .and_then(|klines| klines.get(self.symbol))
                .and_then(Value::as_object)
                .and_then(|durations| durations.get(&duration_key))
                .and_then(|payload| payload.get("data"))
                .and_then(Value::as_object)
            else {
                continue;
            };
            for row in rows.values() {
                let bar = history_bar(row);
                if let Some(datetime) = bar.get("datetime").and_then(Value::as_i64)
                    && datetime > 0
                    && datetime < self.before_ns
                {
                    self.bars.insert(datetime, bar);
                }
            }
        }
        if !self.more_data && !self.bars.is_empty() {
            return true;
        }
        if self.chart_ready {
            self.ready_frames += 1;
            if !self.bars.is_empty() || self.ready_frames >= 2 {
                return true;
            }
        } else if self.bars.len() >= self.view_width {
            if self.bars.len() == self.previous_collected {
                self.stale_peeks += 1;
            } else {
                self.stale_peeks = 0;
            }
            self.previous_collected = self.bars.len();
            if self.stale_peeks >= 1 {
                return true;
            }
        }
        false
    }
}

async fn fetch_page_on(
    ws: &mut TqWs,
    symbol: &str,
    duration_ns: i64,
    before_ns: i64,
    limit: usize,
) -> Result<Vec<Value>, String> {
    let view_width = limit.clamp(200, 2000);
    let chart_id = next_chart_id();
    ws.send_request(&TqRequest::SetChart {
        chart_id: chart_id.clone(),
        ins_list: symbol.to_string(),
        duration: duration_ns,
        view_width: view_width as i64,
        focus_datetime: Some(before_ns),
        focus_position: Some(view_width as i64),
    })
    .await?;

    let mut collector = HistoryPageCollector::new(symbol, duration_ns, before_ns, view_width);
    let mut settled = false;
    for _ in 0..MAX_HISTORY_LOOPS {
        ws.send_request(&TqRequest::PeekMessage).await?;
        let message = ws.recv_message().await?;
        if let TqMessage::RtnData { data } = message
            && collector.apply_frame(&data, &chart_id)
        {
            settled = true;
            break;
        }
    }
    if collector.bars.is_empty() && !settled {
        return Err(format!(
            "history page did not settle after {MAX_HISTORY_LOOPS} messages for {symbol}"
        ));
    }
    Ok(collector.bars.into_values().collect())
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

    #[test]
    fn history_page_ignores_initial_empty_ack() {
        let symbol = "KQ.m@SHFE.rb";
        let duration = 300_000_000_000_i64;
        let mut collector = HistoryPageCollector::new(symbol, duration, 10_000, 2000);
        let initial = vec![json!({"account_id": "", "ins_list": "", "mdhis_more_data": false})];
        assert!(!collector.apply_frame(&initial, "chart"));
        let ack = vec![json!({
            "charts": {"chart": {"ready": false, "more_data": false, "state": {"aid": "set_chart"}}},
            "klines": {symbol: {duration.to_string(): {"last_id": -1}}},
            "mdhis_more_data": false
        })];
        assert!(!collector.apply_frame(&ack, "chart"));
        assert!(collector.bars.is_empty());

        let data = vec![json!({
            "klines": {symbol: {duration.to_string(): {"data": {
                "2": {"datetime": 9500, "open": 1.0, "high": 2.0, "low": 0.5, "close": 1.5, "volume": 10},
                "1": {"datetime": 9000, "open": 1.0, "high": 2.0, "low": 0.5, "close": 1.5, "volume": 10},
                "3": {"datetime": 10_000, "open": 1.0, "high": 2.0, "low": 0.5, "close": 1.5, "volume": 10}
            }}}},
            "mdhis_more_data": false
        })];
        assert!(collector.apply_frame(&data, "chart"));
        let bars: Vec<Value> = collector.bars.into_values().collect();
        assert_eq!(bars.len(), 2);
        assert_eq!(bars[0]["datetime"], 9000);
        assert_eq!(bars[1]["datetime"], 9500);
    }

    #[test]
    fn history_page_accepts_empty_chart_after_two_ready_frames() {
        let mut collector = HistoryPageCollector::new("KQ.i@CZCE.JR", 60_000_000_000, 10_000, 2000);
        let ready = json!({
            "charts": {"chart": {"ready": true, "more_data": false, "state": {"ready": true, "more_data": false}}},
            "mdhis_more_data": false
        });
        assert!(!collector.apply_frame(std::slice::from_ref(&ready), "chart"));
        assert!(collector.apply_frame(std::slice::from_ref(&ready), "chart"));
        assert!(collector.bars.is_empty());
    }

    #[test]
    fn history_page_nested_ready_settles_nonempty_bars() {
        let symbol = "KQ.m@DCE.m";
        let duration = 60_000_000_000_i64;
        let mut collector = HistoryPageCollector::new(symbol, duration, 10_000, 2000);
        let frame = vec![json!({
            "charts": {"chart": {"state": {"ready": true, "more_data": true}}},
            "klines": {symbol: {duration.to_string(): {"data": {
                "1": {"datetime": 9000, "open": 1.0, "high": 2.0, "low": 0.5, "close": 1.5, "volume": 3}
            }}}},
            "mdhis_more_data": true
        })];
        assert!(collector.apply_frame(&frame, "chart"));
        assert_eq!(collector.bars.len(), 1);
    }
}
