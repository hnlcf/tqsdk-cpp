use std::collections::{BTreeMap, BTreeSet, VecDeque};
use std::time::{Duration, Instant};

use serde::Deserialize;
use tqsdk_ipc::Offset;

#[derive(Debug, Clone, Default)]
pub struct RiskOrder {
    pub instrument_id: String,
    pub offset: Offset,
    pub volume: u64,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize)]
pub enum RiskRuleKind {
    #[serde(rename = "OPEN_COUNT_LIMIT")]
    OpenCountLimit,
    #[serde(rename = "OPEN_VOLUME_LIMIT")]
    OpenVolumeLimit,
    #[serde(rename = "ORDER_RATE_LIMIT")]
    OrderRateLimit,
}

impl RiskRuleKind {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::OpenCountLimit => "OPEN_COUNT_LIMIT",
            Self::OpenVolumeLimit => "OPEN_VOLUME_LIMIT",
            Self::OrderRateLimit => "ORDER_RATE_LIMIT",
        }
    }
}

#[derive(Debug, Clone, Deserialize, Default)]
pub struct RiskRuleSpec {
    #[serde(default, rename = "type")]
    pub kind: Option<RiskRuleKind>,
    #[serde(default)]
    pub limit: u64,
    #[serde(default)]
    pub symbols: Vec<String>,
    #[serde(default)]
    pub window_ms: u64,
}

/// A reserved risk slot held while an order is in flight. It must be either
/// committed (gateway accepted) or released (rejected/failed).
#[derive(Debug, Clone)]
pub struct RiskReservation {
    id: u64,
    order: RiskOrder,
    rule_ids: Vec<u64>,
}

#[derive(Debug)]
struct Rule {
    id: u64,
    kind: RuleKind,
}

#[derive(Debug)]
enum RuleKind {
    OpenCount {
        limit: u64,
        symbols: BTreeSet<String>,
        counts: BTreeMap<String, u64>,
        reserved: BTreeMap<String, u64>,
    },
    OpenVolume {
        limit: u64,
        symbols: BTreeSet<String>,
        volumes: BTreeMap<String, u64>,
        reserved: BTreeMap<String, u64>,
    },
    OrderRate {
        limit: u64,
        window: Duration,
        accepted: VecDeque<Instant>,
        /// reservation id -> reservation timestamp
        pending: BTreeMap<u64, Instant>,
    },
}

impl Rule {
    fn applies(&self, order: &RiskOrder) -> bool {
        match &self.kind {
            RuleKind::OpenCount { symbols, .. } | RuleKind::OpenVolume { symbols, .. } => {
                symbols.contains(&order.instrument_id)
            }
            RuleKind::OrderRate { .. } => true,
        }
    }

    fn check(&mut self, order: &RiskOrder, now: Instant, include_reserved: bool) -> Option<String> {
        match &mut self.kind {
            RuleKind::OpenCount {
                limit,
                symbols,
                counts,
                reserved,
            } => {
                if !symbols.contains(&order.instrument_id) {
                    return None;
                }
                let committed = counts.get(&order.instrument_id).copied().unwrap_or(0);
                let reserved_count = if include_reserved {
                    reserved.get(&order.instrument_id).copied().unwrap_or(0)
                } else {
                    0
                };
                if committed.saturating_add(reserved_count) >= *limit {
                    return Some(format!(
                        "触发风控：合约 {} 交易日内开仓次数上限 {}",
                        order.instrument_id, limit
                    ));
                }
                None
            }
            RuleKind::OpenVolume {
                limit,
                symbols,
                volumes,
                reserved,
            } => {
                if !symbols.contains(&order.instrument_id) {
                    return None;
                }
                let committed = volumes.get(&order.instrument_id).copied().unwrap_or(0);
                let reserved_volume = if include_reserved {
                    reserved.get(&order.instrument_id).copied().unwrap_or(0)
                } else {
                    0
                };
                if committed
                    .saturating_add(reserved_volume)
                    .saturating_add(order.volume)
                    > *limit
                {
                    return Some(format!(
                        "触发风控：合约 {} 交易日内开仓手数上限 {}",
                        order.instrument_id, limit
                    ));
                }
                None
            }
            RuleKind::OrderRate {
                limit,
                window,
                accepted,
                pending,
            } => {
                let cutoff = now.checked_sub(*window).unwrap_or(now);
                while accepted.front().is_some_and(|time| *time < cutoff) {
                    accepted.pop_front();
                }
                pending.retain(|_, time| *time >= cutoff);
                let pending_count = if include_reserved {
                    pending.len() as u64
                } else {
                    0
                };
                if (accepted.len() as u64).saturating_add(pending_count) >= *limit {
                    return Some(format!(
                        "触发风控：报单频率超过 {} 笔/{}ms",
                        limit,
                        window.as_millis()
                    ));
                }
                None
            }
        }
    }

    fn reserve(&mut self, order: &RiskOrder, reservation_id: u64, now: Instant) {
        match &mut self.kind {
            RuleKind::OpenCount {
                symbols, reserved, ..
            } => {
                if symbols.contains(&order.instrument_id) {
                    *reserved.entry(order.instrument_id.clone()).or_insert(0) += 1;
                }
            }
            RuleKind::OpenVolume {
                symbols, reserved, ..
            } => {
                if symbols.contains(&order.instrument_id) {
                    *reserved.entry(order.instrument_id.clone()).or_insert(0) += order.volume;
                }
            }
            RuleKind::OrderRate { pending, .. } => {
                pending.insert(reservation_id, now);
            }
        }
    }

    fn commit(&mut self, order: &RiskOrder, reservation_id: Option<u64>, now: Instant) {
        match &mut self.kind {
            RuleKind::OpenCount {
                symbols,
                counts,
                reserved,
                ..
            } => {
                if !symbols.contains(&order.instrument_id) {
                    return;
                }
                if reservation_id.is_some()
                    && let Some(value) = reserved.get_mut(&order.instrument_id)
                {
                    *value = value.saturating_sub(1);
                }
                *counts.entry(order.instrument_id.clone()).or_insert(0) += 1;
            }
            RuleKind::OpenVolume {
                symbols,
                volumes,
                reserved,
                ..
            } => {
                if !symbols.contains(&order.instrument_id) {
                    return;
                }
                if reservation_id.is_some()
                    && let Some(value) = reserved.get_mut(&order.instrument_id)
                {
                    *value = value.saturating_sub(order.volume);
                }
                *volumes.entry(order.instrument_id.clone()).or_insert(0) += order.volume;
            }
            RuleKind::OrderRate {
                accepted, pending, ..
            } => {
                if let Some(id) = reservation_id {
                    pending.remove(&id);
                }
                accepted.push_back(now);
            }
        }
    }

    fn release(&mut self, order: &RiskOrder, reservation_id: u64) {
        match &mut self.kind {
            RuleKind::OpenCount { reserved, .. } => {
                if let Some(value) = reserved.get_mut(&order.instrument_id) {
                    *value = value.saturating_sub(1);
                }
            }
            RuleKind::OpenVolume { reserved, .. } => {
                if let Some(value) = reserved.get_mut(&order.instrument_id) {
                    *value = value.saturating_sub(order.volume);
                }
            }
            RuleKind::OrderRate { pending, .. } => {
                pending.remove(&reservation_id);
            }
        }
    }

    fn reset_daily(&mut self) {
        match &mut self.kind {
            RuleKind::OpenCount {
                counts, reserved, ..
            } => {
                counts.clear();
                reserved.clear();
            }
            RuleKind::OpenVolume {
                volumes, reserved, ..
            } => {
                volumes.clear();
                reserved.clear();
            }
            RuleKind::OrderRate {
                accepted, pending, ..
            } => {
                accepted.clear();
                pending.clear();
            }
        }
    }
}

#[derive(Debug, Default)]
pub struct RiskManager {
    rules: Vec<Rule>,
    next_rule_id: u64,
    next_reservation_id: u64,
}

impl RiskManager {
    pub fn add(&mut self, spec: RiskRuleSpec) -> Result<(), String> {
        let symbols: BTreeSet<String> = spec.symbols.into_iter().collect();
        let Some(kind) = spec.kind else {
            return Err("unknown risk rule".to_string());
        };
        self.next_rule_id = self.next_rule_id.saturating_add(1);
        let kind = match kind {
            RiskRuleKind::OpenCountLimit => RuleKind::OpenCount {
                limit: spec.limit,
                symbols,
                counts: BTreeMap::new(),
                reserved: BTreeMap::new(),
            },
            RiskRuleKind::OpenVolumeLimit => RuleKind::OpenVolume {
                limit: spec.limit,
                symbols,
                volumes: BTreeMap::new(),
                reserved: BTreeMap::new(),
            },
            RiskRuleKind::OrderRateLimit => RuleKind::OrderRate {
                limit: spec.limit,
                window: Duration::from_millis(spec.window_ms.max(1)),
                accepted: VecDeque::new(),
                pending: BTreeMap::new(),
            },
        };
        self.rules.push(Rule {
            id: self.next_rule_id,
            kind,
        });
        Ok(())
    }

    pub fn clear(&mut self) {
        self.rules.clear();
    }

    pub fn reset_daily(&mut self) {
        for rule in &mut self.rules {
            rule.reset_daily();
        }
    }

    pub fn size(&self) -> usize {
        self.rules.len()
    }

    /// Non-mutating (except window pruning) compatibility check used by tests
    /// and diagnostics. Trading insert uses `reserve` instead.
    pub fn check_insert(&mut self, order: &RiskOrder) -> Option<String> {
        if order.offset != Offset::OPEN {
            return None;
        }
        let now = Instant::now();
        for rule in &mut self.rules {
            if let Some(error) = rule.check(order, now, true) {
                return Some(error);
            }
        }
        None
    }

    pub fn on_insert(&mut self, order: &RiskOrder) {
        if order.offset != Offset::OPEN {
            return;
        }
        let now = Instant::now();
        for rule in &mut self.rules {
            if rule.applies(order) {
                rule.commit(order, None, now);
            }
        }
    }

    /// Atomically validate and reserve capacity across all rules.
    pub fn reserve(&mut self, order: &RiskOrder) -> Result<Option<RiskReservation>, String> {
        if order.offset != Offset::OPEN {
            return Ok(None);
        }
        let now = Instant::now();
        for rule in &mut self.rules {
            if rule.applies(order)
                && let Some(error) = rule.check(order, now, true)
            {
                return Err(error);
            }
        }
        self.next_reservation_id = self.next_reservation_id.wrapping_add(1);
        let reservation_id = self.next_reservation_id;
        let mut rule_ids = Vec::new();
        for rule in &mut self.rules {
            if rule.applies(order) {
                rule.reserve(order, reservation_id, now);
                rule_ids.push(rule.id);
            }
        }
        Ok(Some(RiskReservation {
            id: reservation_id,
            order: order.clone(),
            rule_ids,
        }))
    }

    pub fn commit(&mut self, reservation: &RiskReservation) {
        let now = Instant::now();
        for rule in &mut self.rules {
            if reservation.rule_ids.contains(&rule.id) {
                rule.commit(&reservation.order, Some(reservation.id), now);
            }
        }
    }

    pub fn release(&mut self, reservation: &RiskReservation) {
        for rule in &mut self.rules {
            if reservation.rule_ids.contains(&rule.id) {
                rule.release(&reservation.order, reservation.id);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn open(volume: u64) -> RiskOrder {
        RiskOrder {
            instrument_id: "SHFE.rb2701".into(),
            offset: Offset::OPEN,
            volume,
        }
    }

    #[test]
    fn reservation_blocks_concurrent_orders_until_committed_or_released() {
        let mut manager = RiskManager::default();
        manager
            .add(RiskRuleSpec {
                kind: Some(RiskRuleKind::OpenVolumeLimit),
                limit: 10,
                symbols: vec!["SHFE.rb2701".into()],
                window_ms: 0,
            })
            .expect("rule");
        let reservation = manager.reserve(&open(6)).expect("reserve").expect("slot");
        assert!(manager.check_insert(&open(5)).is_some());
        assert!(manager.reserve(&open(5)).is_err());
        let second = manager
            .reserve(&open(4))
            .expect("second reserve")
            .expect("slot");
        assert!(manager.reserve(&open(1)).is_err());
        manager.commit(&reservation);
        manager.release(&second);
        assert!(manager.reserve(&open(4)).is_ok());
    }

    #[test]
    fn daily_reset_clears_counters_but_keeps_rules() {
        let mut manager = RiskManager::default();
        manager
            .add(RiskRuleSpec {
                kind: Some(RiskRuleKind::OpenCountLimit),
                limit: 1,
                symbols: vec!["SHFE.rb2701".into()],
                window_ms: 0,
            })
            .expect("rule");
        manager.on_insert(&open(1));
        assert!(manager.check_insert(&open(1)).is_some());
        manager.reset_daily();
        assert_eq!(manager.size(), 1);
        assert!(manager.check_insert(&open(1)).is_none());
    }
}
