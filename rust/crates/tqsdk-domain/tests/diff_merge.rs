use serde_json::json;
use tqsdk_domain::{MarketState, Quote};

#[test]
fn quote_single_field_and_changed_set() {
    let mut quote = Quote::placeholder("SHFE.rb2610");
    let changed = quote.merge_patch(json!({"last_price": 3800.0}).as_object().expect("object"));
    assert_eq!(quote.f64("last_price"), Some(3800.0));
    assert_eq!(changed.into_iter().collect::<Vec<_>>(), vec!["last_price"]);
}

#[test]
fn quote_multiple_fields_and_integer_to_double() {
    let mut quote = Quote::placeholder("X");
    let changed = quote.merge_patch(
        json!({"last_price": 3800, "volume": 42, "datetime": "2026-10-22 10:00:00"})
            .as_object()
            .expect("object"),
    );
    assert_eq!(quote.f64("last_price"), Some(3800.0));
    assert_eq!(quote.u64("volume"), 42);
    assert_eq!(quote.data.get_str("datetime"), Some("2026-10-22 10:00:00"));
    assert_eq!(changed.len(), 3);
}

#[test]
fn quote_incremental_keeps_untouched_fields() {
    let mut quote = Quote::placeholder("X");
    quote.merge_patch(
        json!({"last_price": 3800.0, "volume": 42})
            .as_object()
            .expect("object"),
    );
    let changed = quote.merge_patch(json!({"last_price": 3801.0}).as_object().expect("object"));
    assert_eq!(changed.into_iter().collect::<Vec<_>>(), vec!["last_price"]);
    assert_eq!(quote.f64("last_price"), Some(3801.0));
    assert_eq!(quote.u64("volume"), 42);
}

#[test]
fn order_lifecycle_merges_incrementally() {
    let mut state = MarketState::new();
    state.apply_trade_data(
        &json!({"trade":{"SHFE.rb2610":{"user":{"orders":{"oid1":{
            "instrument_id":"SHFE.rb2610","direction":"BUY","offset":"OPEN",
            "volume_orign":1,"volume_left":1,"status":"ALIVE","is_dead":false
        }}}}}}),
        false,
    );
    let order = state.trading.orders.get("oid1").expect("order");
    assert_eq!(order.get_str("instrument_id"), Some("SHFE.rb2610"));
    assert_eq!(order.get_str("direction"), Some("BUY"));
    assert_eq!(order.get_str("offset"), Some("OPEN"));
    assert_eq!(order.get_str("status"), Some("ALIVE"));
    assert_eq!(order.get_u64("volume_left"), Some(1));

    state.apply_trade_data(
        &json!({"trade":{"SHFE.rb2610":{"user":{"orders":{"oid1":{
            "volume_left":0,"status":"FINISHED","is_dead":true
        }}}}}}),
        false,
    );
    let order = state.trading.orders.get("oid1").expect("order");
    assert_eq!(order.get_u64("volume_left"), Some(0));
    assert_eq!(order.get_str("status"), Some("FINISHED"));
    assert_eq!(order.to_json()["is_dead"], serde_json::json!(true));
}

#[test]
fn repeated_full_order_does_not_report_changed() {
    let mut state = MarketState::new();
    let order = json!({"trade":{"SHFE.rb2610":{"user":{"orders":{"oid1":{
        "direction":"BUY","offset":"OPEN","volume_orign":1,
        "volume_left":1,"status":"ALIVE","is_dead":false,
        "last_msg":"未成交","limit_price":3800.0
    }}}}}});
    assert!(state.apply_trade_data(&order, false));
    assert!(!state.apply_trade_data(&order, false));
}

#[test]
fn trade_new_append() {
    let mut state = MarketState::new();
    state.apply_trade_data(
        &json!({"trade":{"SHFE.rb2610":{"user":{"trades":{"tid1":{
            "order_id":"oid1","instrument_id":"SHFE.rb2610",
            "direction":"BUY","offset":"OPEN","volume":1,"price":3800.0,
            "trade_date_time":1700000000000000000u64
        }}}}}}),
        false,
    );
    let trade = state.trading.trades.get("tid1").expect("trade");
    assert_eq!(trade.get_str("trade_id"), Some("tid1"));
    assert_eq!(trade.get_str("order_id"), Some("oid1"));
    assert_eq!(trade.get_u64("volume"), Some(1));
    assert_eq!(trade.get_f64("price"), Some(3800.0));
    assert_eq!(
        trade.get_u64("trade_date_time"),
        Some(1_700_000_000_000_000_000)
    );
}

#[test]
fn position_merge_preserves_untouched_fields() {
    let mut state = MarketState::new();
    state.apply_trade_data(
        &json!({"trade":{"":{"user":{"positions":{"SHFE.rb2610":{
            "volume_long":2,"volume_long_today":1,"open_price_long":3800.0,
            "last_price":3810.0,"float_profit_long":200.0
        }}}}}}),
        false,
    );
    let position = state
        .trading
        .positions
        .get("SHFE.rb2610")
        .expect("position");
    assert_eq!(position.get_str("instrument_id"), Some("SHFE.rb2610"));
    assert_eq!(position.get_u64("volume_long"), Some(2));
    assert_eq!(position.get_u64("volume_long_today"), Some(1));
    assert_eq!(position.get_f64("open_price_long"), Some(3800.0));
    assert_eq!(position.get_f64("last_price"), Some(3810.0));
}

#[test]
fn account_merge_sets_currency_and_fields() {
    let mut state = MarketState::new();
    state.apply_trade_data(
        &json!({"trade":{"acc1":{"user":{"accounts":{"CNY":{
            "balance":1000000.0,"available":900000.0,"margin":100000.0
        }}}}}}),
        false,
    );
    assert_eq!(state.trading.account.get_str("currency"), Some("CNY"));
    assert_eq!(state.trading.account.get_f64("balance"), Some(1_000_000.0));
    assert_eq!(state.trading.account.get_f64("available"), Some(900_000.0));
}
