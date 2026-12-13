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
