use serde_json::json;
use tqsdk_domain::{Entity, KlineStream, Quote, Scalar, TickSeries};

fn quote(symbol: &str, fields: serde_json::Value) -> Quote {
    let mut quote = Quote::placeholder(symbol);
    quote.merge_patch(fields.as_object().expect("object"));
    quote
}

#[test]
fn kline_reset_and_update_sorts_dedups() {
    let mut stream = KlineStream::new("SHFE.rb2701", 60_000_000_000);
    assert!(stream.apply_update(&json!({
        "reset": true,
        "bars": [
            {"datetime": 2, "open": 2.0, "close": 2.0, "volume": 2},
            {"datetime": 1, "open": 1.0, "close": 1.0, "volume": 1}
        ]
    })));
    assert_eq!(stream.bars.len(), 2);
    assert_eq!(stream.bars[0].datetime, 1);
    assert!(stream.apply_update(&json!({
        "bars": [
            {"datetime": 2, "open": 2.0, "close": 3.0, "volume": 5},
            {"datetime": 3, "open": 3.0, "close": 4.0, "volume": 1}
        ]
    })));
    assert_eq!(stream.bars.len(), 3);
    assert_eq!(stream.bars[1].close, Some(3.0));
    assert_eq!(stream.bars[2].datetime, 3);
}

#[test]
fn tick_series_ignores_duplicate_and_prunes_to_capacity() {
    let mut quote = quote(
        "SHFE.rb2701",
        json!({"datetime": "2026-12-13 10:00:00", "last_price": 3800.0, "volume": 1}),
    );
    let mut series = TickSeries::new(2);
    assert!(series.append_quote(&quote));
    assert!(!series.append_quote(&quote));
    quote.merge_patch(
        json!({"datetime": "2026-12-13 10:00:01", "last_price": 3801.0, "volume": 2})
            .as_object()
            .expect("object"),
    );
    assert!(series.append_quote(&quote));
    quote.merge_patch(
        json!({"datetime": "2026-12-13 10:00:02", "last_price": 3802.0, "volume": 3})
            .as_object()
            .expect("object"),
    );
    assert!(series.append_quote(&quote));
    assert_eq!(series.data.len(), 2);
    assert_eq!(series.data.back().expect("tick").last_price, Some(3802.0));
}

#[test]
fn entity_merge_reports_only_changed_fields() {
    let mut entity = Entity::default();
    let changed = entity.merge_patch(
        json!({"balance": 1_000_000.0, "currency": "CNY"})
            .as_object()
            .expect("object"),
    );
    assert_eq!(changed.len(), 2);
    let changed = entity.merge_patch(json!({"balance": 1_000_000.0}).as_object().expect("object"));
    assert!(changed.is_empty());
    assert_eq!(entity.get_f64("balance"), Some(1_000_000.0));
    assert_eq!(entity.get_str("currency"), Some("CNY"));
}

#[test]
fn entity_ignores_nested_payloads() {
    let mut entity = Entity::default();
    let changed = entity.merge_patch(
        json!({"nested": {"a": 1}, "volume": 2})
            .as_object()
            .expect("object"),
    );
    assert_eq!(changed.into_iter().collect::<Vec<_>>(), vec!["volume"]);
    assert_eq!(entity.get("nested"), None);
}

#[test]
fn scalar_unknown_double_becomes_null() {
    let scalar = Scalar::from_json(&json!(f64::NAN));
    assert_eq!(scalar, Some(Scalar::Null));
    let mut quote = Quote::placeholder("X");
    quote.merge_patch(
        json!({"last_price": null, "volume": 1})
            .as_object()
            .expect("object"),
    );
    assert_eq!(quote.f64("last_price"), None);
    assert_eq!(quote.u64("volume"), 1);
}
