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

#[derive(Debug)]
enum RiskRule {
    OpenCount {
        limit: u64,
        symbols: BTreeSet<String>,
        counts: BTreeMap<String, u64>,
    },
    OpenVolume {
        limit: u64,
        symbols: BTreeSet<String>,
        volumes: BTreeMap<String, u64>,
    },
    OrderRate {
        limit: u64,
        window: Duration,
        accepted: VecDeque<Instant>,
    },
}

#[derive(Debug, Default)]
pub struct RiskManager {
    rules: Vec<RiskRule>,
}

impl RiskManager {
    pub fn add(&mut self, spec: RiskRuleSpec) -> Result<(), String> {
        let symbols: BTreeSet<String> = spec.symbols.into_iter().collect();
        let Some(kind) = spec.kind else {
            return Err("unknown risk rule".to_string());
        };
        let rule = match kind {
            RiskRuleKind::OpenCountLimit => RiskRule::OpenCount {
                limit: spec.limit,
                symbols,
                counts: BTreeMap::new(),
            },
            RiskRuleKind::OpenVolumeLimit => RiskRule::OpenVolume {
                limit: spec.limit,
                symbols,
                volumes: BTreeMap::new(),
            },
            RiskRuleKind::OrderRateLimit => RiskRule::OrderRate {
                limit: spec.limit,
                window: Duration::from_millis(spec.window_ms.max(1)),
                accepted: VecDeque::new(),
            },
        };
        self.rules.push(rule);
        Ok(())
    }

    pub fn clear(&mut self) {
        self.rules.clear();
    }

    pub fn size(&self) -> usize {
        self.rules.len()
    }

    pub fn check_insert(&mut self, order: &RiskOrder) -> Option<String> {
        if order.offset != Offset::OPEN {
            return None;
        }
        for rule in &mut self.rules {
            match rule {
                RiskRule::OpenCount {
                    limit,
                    symbols,
                    counts,
                } => {
                    if !symbols.contains(&order.instrument_id) {
                        continue;
                    }
                    if counts.get(&order.instrument_id).copied().unwrap_or(0) >= *limit {
                        return Some(format!(
                            "触发风控：合约 {} 交易日内开仓次数上限 {}",
                            order.instrument_id, limit
                        ));
                    }
                }
                RiskRule::OpenVolume {
                    limit,
                    symbols,
                    volumes,
                } => {
                    if !symbols.contains(&order.instrument_id) {
                        continue;
                    }
                    let current = volumes.get(&order.instrument_id).copied().unwrap_or(0);
                    if current.saturating_add(order.volume) > *limit {
                        return Some(format!(
                            "触发风控：合约 {} 交易日内开仓手数上限 {}",
                            order.instrument_id, limit
                        ));
                    }
                }
                RiskRule::OrderRate {
                    limit,
                    window,
                    accepted,
                } => {
                    let cutoff = Instant::now()
                        .checked_sub(*window)
                        .unwrap_or_else(Instant::now);
                    while accepted.front().is_some_and(|time| *time < cutoff) {
                        accepted.pop_front();
                    }
                    if accepted.len() as u64 >= *limit {
                        return Some(format!(
                            "触发风控：报单频率超过 {} 笔/{}ms",
                            limit,
                            window.as_millis()
                        ));
                    }
                }
            }
        }
        None
    }

    pub fn on_insert(&mut self, order: &RiskOrder) {
        if order.offset != Offset::OPEN {
            return;
        }
        for rule in &mut self.rules {
            match rule {
                RiskRule::OpenCount {
                    symbols, counts, ..
                } => {
                    if symbols.contains(&order.instrument_id) {
                        *counts.entry(order.instrument_id.clone()).or_insert(0) += 1;
                    }
                }
                RiskRule::OpenVolume {
                    symbols, volumes, ..
                } => {
                    if symbols.contains(&order.instrument_id) {
                        *volumes.entry(order.instrument_id.clone()).or_insert(0) += order.volume;
                    }
                }
                RiskRule::OrderRate { accepted, .. } => accepted.push_back(Instant::now()),
            }
        }
    }
}
