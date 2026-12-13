use serde_json::{Value, json};
use tqsdk_gateway::tq_protocol::TqMessage;
use tqsdk_gateway::tq_ws::TqWs;

#[derive(Debug, Clone)]
pub struct HistoryOptions {
    pub host: String,
    pub port: u16,
    pub path: String,
    pub helper: String,
}

impl Default for HistoryOptions {
    fn default() -> Self {
        Self {
            host: "free-openmd.shinnytech.com".to_string(),
            port: 443,
            path: "/t/md/front/mobile".to_string(),
            helper: std::env::var("TQSDK_ARCHIVE_HISTORY_HELPER").unwrap_or_default(),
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
    if !options.helper.is_empty()
        && let Ok(Some(bars)) = helper_page(options, symbol, duration_ns, before_ns, limit).await
    {
        return Ok(bars);
    }
    let mut ws = TqWs::connect(&options.host, options.port, &options.path, None).await?;
    let chart_id = format!("{:032x}", now_ns() as u128);
    ws.send_json(&json!({
        "aid": "set_chart",
        "chart_id": chart_id,
        "ins_list": symbol,
        "duration": duration_ns,
        "view_width": limit.clamp(200, 2000),
        "focus_datetime": before_ns,
        "focus_position": limit.clamp(200, 2000),
    }))
    .await?;
    ws.send_json(&json!({"aid": "peek_message"})).await?;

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
        ws.send_json(&json!({"aid": "peek_message"})).await?;
    }
    Ok(bars.into_values().collect())
}

async fn helper_page(
    options: &HistoryOptions,
    symbol: &str,
    duration_ns: i64,
    before_ns: i64,
    limit: usize,
) -> Result<Option<Vec<Value>>, String> {
    let output = tokio::process::Command::new(&options.helper)
        .arg(symbol)
        .arg(duration_ns.to_string())
        .arg(before_ns.to_string())
        .arg(limit.to_string())
        .arg(&options.host)
        .arg(options.port.to_string())
        .arg(&options.path)
        .output()
        .await
        .map_err(|error| format!("history helper {}: {error}", options.helper))?;
    if !output.status.success() {
        return Err(String::from_utf8_lossy(&output.stderr).trim().to_string());
    }
    let value: Value = serde_json::from_slice(&output.stdout)
        .map_err(|error| format!("history helper JSON: {error}"))?;
    if value.get("ok").and_then(Value::as_bool) != Some(true) {
        return Err(value
            .get("error")
            .and_then(Value::as_str)
            .unwrap_or("history helper failed")
            .to_string());
    }
    Ok(Some(
        value
            .get("bars")
            .and_then(Value::as_array)
            .cloned()
            .unwrap_or_default(),
    ))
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
