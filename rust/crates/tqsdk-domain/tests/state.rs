use std::path::{Path, PathBuf};

use serde_json::Value;
use tqsdk_domain::{MarketState, Quote};

fn repo_root() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../..")
        .canonicalize()
        .expect("repo root")
}

fn find_record(file: &str, case_id: &str) -> Value {
    let path = repo_root().join("contracts/golden").join(file);
    let text = std::fs::read_to_string(&path).expect("corpus");
    for line in text.lines().filter(|line| !line.trim().is_empty()) {
        let record: Value = serde_json::from_str(line).expect("record");
        if record["case_id"] == case_id {
            return record;
        }
    }
    panic!("missing case {case_id}");
}

#[test]
fn quote_placeholder_matches_cpp_golden() {
    let record = find_record("rest/http.jsonl", "rest.quote.placeholder");
    let quote = Quote::placeholder("SHFE.rb2701");
    assert_eq!(quote.full_json(), record["body"]);
}

#[test]
fn quote_full_patch_matches_cpp_golden() {
    let record = find_record("rest/http.jsonl", "rest.quote");
    let body = record["body"].as_object().expect("quote object");
    let mut quote = Quote::placeholder("SHFE.rb2701");
    quote.merge_patch(body);
    assert_eq!(quote.full_json(), record["body"]);
    assert_eq!(quote.f64("last_price"), Some(3800.0));
}

#[test]
fn kline_merge_sorts_and_upserts() {
    let mut state = MarketState::new();
    let first = serde_json::json!({
        "klines": {"SHFE.rb2701": {"60000000000": {
            "reset": true,
            "bars": [
                {"datetime": 2, "open": 2.0, "high": 2.0, "low": 2.0, "close": 2.0, "volume": 2},
                {"datetime": 1, "open": 1.0, "high": 1.0, "low": 1.0, "close": 1.0, "volume": 1}
            ]
        }}}
    });
    assert!(state.apply_market_data(&first));
    let stream = state
        .klines
        .get(&("SHFE.rb2701".to_string(), 60_000_000_000))
        .expect("stream");
    assert_eq!(stream.bars.len(), 2);
    assert_eq!(stream.bars[0].datetime, 1);

    let patch = serde_json::json!({
        "klines": {"SHFE.rb2701": {"60000000000": {
            "reset": false,
            "bars": [{"datetime": 2, "open": 2.0, "high": 3.0, "low": 2.0, "close": 3.0, "volume": 4}]
        }}}
    });
    assert!(state.apply_market_data(&patch));
    let stream = state
        .klines
        .get(&("SHFE.rb2701".to_string(), 60_000_000_000))
        .expect("stream");
    assert_eq!(stream.bars.len(), 2);
    assert_eq!(stream.bars[1].close, Some(3.0));
    assert_eq!(stream.bars[1].volume, 4);
}

#[test]
fn trade_diff_creates_typed_defaults_and_order() {
    let record = find_record("ipc/frames.jsonl", "ipc.trade_push.json");
    let mut state = MarketState::new();
    assert!(state.apply_trade_data(&record["decoded"]["data"], false));
    let order = state.trading.orders.get("rid-golden-1").expect("order");
    assert_eq!(order.get_str("status"), Some("ALIVE"));
    assert_eq!(order.get_str("direction"), Some("BUY"));
    assert_eq!(order.get_u64("volume_left"), Some(1));
    assert_eq!(state.trading.account.get_str("currency"), Some("CNY"));
    assert_eq!(state.trading.account.get_f64("balance"), Some(1_000_000.0));
}

#[test]
fn tick_series_appends_only_valid_changed_quotes() {
    let record = find_record("rest/http.jsonl", "rest.quote");
    let body = record["body"].as_object().expect("quote object");
    let mut quote = Quote::placeholder("SHFE.rb2701");
    quote.merge_patch(body);
    let mut state = MarketState::new();
    state.ensure_quote("SHFE.rb2701").merge_patch(body);
    let series = state.ensure_tick_series("SHFE.rb2701", 10);
    assert!(series.append_quote(&quote));
    assert_eq!(series.data.len(), 1);
    assert!(!series.append_quote(&quote));
    assert_eq!(series.data[0].last_price, Some(3800.0));
}
