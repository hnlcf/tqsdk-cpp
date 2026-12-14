use tqsdk_ipc::Offset;
use tqsdk_serve::risk::{RiskManager, RiskOrder, RiskRuleKind, RiskRuleSpec};

fn open(symbol: &str, volume: u64) -> RiskOrder {
    RiskOrder {
        instrument_id: symbol.to_string(),
        offset: Offset::OPEN,
        volume,
    }
}

#[test]
fn open_count_limit_rejects_after_limit() {
    let mut manager = RiskManager::default();
    manager
        .add(RiskRuleSpec {
            kind: Some(RiskRuleKind::OpenCountLimit),
            limit: 2,
            symbols: vec!["SHFE.rb2701".into()],
            window_ms: 0,
        })
        .expect("rule");
    assert!(manager.check_insert(&open("SHFE.rb2701", 1)).is_none());
    manager.on_insert(&open("SHFE.rb2701", 1));
    assert!(manager.check_insert(&open("SHFE.rb2701", 1)).is_none());
    manager.on_insert(&open("SHFE.rb2701", 1));
    assert_eq!(
        manager.check_insert(&open("SHFE.rb2701", 1)).as_deref(),
        Some("触发风控：合约 SHFE.rb2701 交易日内开仓次数上限 2")
    );
}

#[test]
fn open_volume_limit_rejects_before_crossing_limit() {
    let mut manager = RiskManager::default();
    manager
        .add(RiskRuleSpec {
            kind: Some(RiskRuleKind::OpenVolumeLimit),
            limit: 10,
            symbols: vec!["SHFE.rb2701".into()],
            window_ms: 0,
        })
        .expect("rule");
    manager.on_insert(&open("SHFE.rb2701", 6));
    assert!(manager.check_insert(&open("SHFE.rb2701", 4)).is_none());
    assert_eq!(
        manager.check_insert(&open("SHFE.rb2701", 5)).as_deref(),
        Some("触发风控：合约 SHFE.rb2701 交易日内开仓手数上限 10")
    );
}

#[test]
fn close_orders_bypass_risk_rules() {
    let mut manager = RiskManager::default();
    manager
        .add(RiskRuleSpec {
            kind: Some(RiskRuleKind::OpenCountLimit),
            limit: 0,
            symbols: vec!["SHFE.rb2701".into()],
            window_ms: 0,
        })
        .expect("rule");
    let close = RiskOrder {
        instrument_id: "SHFE.rb2701".into(),
        offset: Offset::CLOSE,
        volume: 1,
    };
    assert!(manager.check_insert(&close).is_none());
}

#[test]
fn clear_removes_rules() {
    let mut manager = RiskManager::default();
    manager
        .add(RiskRuleSpec {
            kind: Some(RiskRuleKind::OpenCountLimit),
            limit: 1,
            symbols: vec!["X".into()],
            window_ms: 0,
        })
        .expect("rule");
    assert_eq!(manager.size(), 1);
    manager.clear();
    assert_eq!(manager.size(), 0);
}

#[test]
fn order_rate_limit_enforces_window_and_recovers() {
    let mut manager = RiskManager::default();
    manager
        .add(RiskRuleSpec {
            kind: Some(RiskRuleKind::OrderRateLimit),
            limit: 2,
            symbols: vec![],
            window_ms: 60,
        })
        .expect("rule");
    assert!(manager.check_insert(&open("SHFE.rb2701", 1)).is_none());
    manager.on_insert(&open("SHFE.rb2701", 1));
    manager.on_insert(&open("SHFE.rb2701", 1));
    assert_eq!(
        manager.check_insert(&open("SHFE.rb2701", 1)).as_deref(),
        Some("触发风控：报单频率超过 2 笔/60ms")
    );
    std::thread::sleep(std::time::Duration::from_millis(80));
    assert!(manager.check_insert(&open("SHFE.rb2701", 1)).is_none());
}

#[test]
fn unknown_rule_and_symbol_scope_and_close_bookkeeping() {
    let mut manager = RiskManager::default();
    let error = manager
        .add(RiskRuleSpec {
            kind: None,
            limit: 0,
            symbols: vec![],
            window_ms: 0,
        })
        .expect_err("unknown rule");
    assert_eq!(error, "unknown risk rule");

    manager
        .add(RiskRuleSpec {
            kind: Some(RiskRuleKind::OpenCountLimit),
            limit: 0,
            symbols: vec!["SHFE.rb2701".into()],
            window_ms: 0,
        })
        .expect("rule");
    manager
        .add(RiskRuleSpec {
            kind: Some(RiskRuleKind::OpenVolumeLimit),
            limit: 5,
            symbols: vec!["SHFE.rb2701".into()],
            window_ms: 0,
        })
        .expect("rule");
    manager.on_insert(&open("SHFE.rb2705", 10));
    manager.on_insert(&RiskOrder {
        instrument_id: "SHFE.rb2701".into(),
        offset: Offset::CLOSE,
        volume: 10,
    });
    assert!(manager.check_insert(&open("SHFE.rb2705", 10)).is_none());
    assert_eq!(
        manager.check_insert(&open("SHFE.rb2701", 1)).as_deref(),
        Some("触发风控：合约 SHFE.rb2701 交易日内开仓次数上限 0")
    );
}
