use serde_json::{Value, json};
use tqsdk_gateway::tq_protocol::{TqMessage, TqRequest};
use tqsdk_gateway::tq_ws::TqWs;

#[derive(Debug, Clone)]
pub struct HistoryOptions {
    pub host: String,
    pub port: u16,
    pub path: String,
    pub proxy: String,
}

impl Default for HistoryOptions {
    fn default() -> Self {
        Self {
            host: "free-openmd.shinnytech.com".to_string(),
            port: 443,
            path: "/t/md/front/mobile".to_string(),
            proxy: String::new(),
        }
    }
}

pub async fn fetch_page(
    options: &HistoryOptions,
    symbol: &str,
    duration_ns: i64,
    before_ns: i64,
    limit: usize,
) -> Result<Vec<Value>, String> {
    if symbol.is_empty() || duration_ns <= 0 || before_ns <= 0 || limit == 0 {
        return Err("invalid kline history request".to_string());
    }
    let proxy = if options.proxy.is_empty() {
        None
    } else {
        Some(options.proxy.as_str())
    };
    let mut ws =
        TqWs::connect_with_proxy(&options.host, options.port, &options.path, None, proxy).await?;
    let chart_id = format!("{:032x}", now_ns() as u128);
    ws.send_request(&TqRequest::SetChart {
        chart_id,
        ins_list: symbol.to_string(),
        duration: duration_ns,
        view_width: limit.clamp(200, 2000) as i64,
        focus_datetime: Some(before_ns),
        focus_position: Some(limit.clamp(200, 2000) as i64),
    })
    .await?;
    ws.send_request(&TqRequest::PeekMessage).await?;

    let mut bars = std::collections::BTreeMap::<i64, Value>::new();
    let mut more_data = true;
    for _ in 0..64 {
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
        if !more_data && !bars.is_empty() {
            break;
        }
        ws.send_request(&TqRequest::PeekMessage).await?;
    }
    Ok(bars.into_values().collect())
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

fn now_ns() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|duration| duration.as_nanos() as i64)
        .unwrap_or(0)
}
