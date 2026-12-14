use std::collections::{BTreeMap, BTreeSet};

use tqsdk_ipc::{KlineSub, SubscribeBody};

/// The complete subscription state the node wants the gateway to hold.
#[derive(Debug, Default, Clone, PartialEq, Eq)]
pub(crate) struct DesiredSubscriptions {
    symbols: BTreeSet<String>,
    klines: BTreeMap<(String, i64), i32>,
}

impl DesiredSubscriptions {
    pub(crate) fn apply(&mut self, body: SubscribeBody) {
        if body.release {
            for symbol in body.symbols {
                self.symbols.remove(&symbol);
            }
            for kline in body.klines {
                self.klines.remove(&(kline.symbol, kline.duration_ns));
            }
            return;
        }
        for symbol in body.symbols {
            if !symbol.is_empty() {
                self.symbols.insert(symbol);
            }
        }
        for kline in body.klines {
            if !kline.symbol.is_empty() && kline.duration_ns > 0 {
                self.klines
                    .insert((kline.symbol, kline.duration_ns), kline.view_width.max(200));
            }
        }
    }

    pub(crate) fn merge(&mut self, other: &Self) {
        for symbol in &other.symbols {
            self.symbols.insert(symbol.clone());
        }
        for (key, width) in &other.klines {
            self.klines
                .entry(key.clone())
                .and_modify(|current| {
                    if *width > *current {
                        *current = *width;
                    }
                })
                .or_insert(*width);
        }
    }

    pub(crate) fn is_empty(&self) -> bool {
        self.symbols.is_empty() && self.klines.is_empty()
    }

    pub(crate) fn body(&self) -> SubscribeBody {
        SubscribeBody {
            symbols: self.symbols.iter().cloned().collect(),
            klines: self
                .klines
                .iter()
                .map(|((symbol, duration_ns), view_width)| KlineSub {
                    symbol: symbol.clone(),
                    duration_ns: *duration_ns,
                    view_width: *view_width,
                })
                .collect(),
            release: false,
        }
    }

    /// Compute minimal release/subscribe frames to move a gateway session from
    /// `sent` to `self`. Releases are emitted before additions.
    pub(crate) fn reconcile(&self, sent: &Self) -> Vec<SubscribeBody> {
        let mut out = Vec::new();
        let removed_symbols: Vec<String> =
            sent.symbols.difference(&self.symbols).cloned().collect();
        let removed_klines: Vec<KlineSub> = sent
            .klines
            .iter()
            .filter(|(key, width)| {
                self.klines
                    .get(*key)
                    .is_none_or(|new_width| new_width != *width)
            })
            .map(|((symbol, duration_ns), _)| KlineSub {
                symbol: symbol.clone(),
                duration_ns: *duration_ns,
                view_width: 200,
            })
            .collect();
        if !removed_symbols.is_empty() || !removed_klines.is_empty() {
            out.push(SubscribeBody {
                symbols: removed_symbols,
                klines: removed_klines,
                release: true,
            });
        }
        let added_symbols: Vec<String> = self.symbols.difference(&sent.symbols).cloned().collect();
        let added_klines: Vec<KlineSub> = self
            .klines
            .iter()
            .filter(|(key, width)| sent.klines.get(*key) != Some(*width))
            .map(|((symbol, duration_ns), view_width)| KlineSub {
                symbol: symbol.clone(),
                duration_ns: *duration_ns,
                view_width: *view_width,
            })
            .collect();
        if !added_symbols.is_empty() || !added_klines.is_empty() {
            out.push(SubscribeBody {
                symbols: added_symbols,
                klines: added_klines,
                release: false,
            });
        }
        out
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use tqsdk_ipc::{KlineSub, StreamMeta, SubscribeBody};

    fn kline(symbol: &str, duration_ns: i64, view_width: i32) -> KlineSub {
        KlineSub {
            symbol: symbol.to_string(),
            duration_ns,
            view_width,
        }
    }

    #[test]
    fn desired_subscriptions_merge_release_and_emit_sorted() {
        let mut desired = DesiredSubscriptions::default();
        desired.apply(SubscribeBody {
            symbols: vec![
                "SHFE.rb2701".to_string(),
                String::new(),
                "SHFE.ag2701".to_string(),
            ],
            klines: vec![
                kline("SHFE.rb2701", 60_000_000_000, 50),
                kline("", 60_000_000_000, 200),
            ],
            release: false,
        });
        desired.apply(SubscribeBody {
            symbols: vec!["SHFE.rb2701".to_string()],
            klines: vec![kline("SHFE.rb2701", 60_000_000_000, 320)],
            release: false,
        });
        let body = desired.body();
        assert_eq!(body.symbols, vec!["SHFE.ag2701", "SHFE.rb2701"]);
        assert_eq!(body.klines.len(), 1);
        assert_eq!(body.klines[0].view_width, 320);
        assert!(!body.release);

        desired.apply(SubscribeBody {
            symbols: vec!["SHFE.ag2701".to_string()],
            klines: vec![kline("SHFE.rb2701", 60_000_000_000, 200)],
            release: true,
        });
        let body = desired.body();
        assert_eq!(body.symbols, vec!["SHFE.rb2701"]);
        assert!(body.klines.is_empty());
    }

    #[test]
    fn reconcile_emits_release_then_add_deltas() {
        let mut desired = DesiredSubscriptions::default();
        desired.apply(SubscribeBody {
            symbols: vec!["SHFE.rb2701".into(), "SHFE.ag2701".into()],
            klines: vec![kline("SHFE.rb2701", 60, 200)],
            release: false,
        });
        let sent = desired.clone();
        desired.apply(SubscribeBody {
            symbols: vec!["SHFE.ag2701".into()],
            klines: Vec::new(),
            release: true,
        });
        desired.apply(SubscribeBody {
            symbols: vec!["DCE.m2701".into()],
            klines: vec![kline("DCE.m2701", 300, 300)],
            release: false,
        });
        let patches = desired.reconcile(&sent);
        assert_eq!(patches.len(), 2);
        assert!(patches[0].release);
        assert_eq!(patches[0].symbols, vec!["SHFE.ag2701"]);
        assert!(!patches[1].release);
        assert_eq!(patches[1].symbols, vec!["DCE.m2701"]);
        assert_eq!(patches[1].klines.len(), 1);
        assert!(desired.reconcile(&desired).is_empty());

        // Keep stream meta referenced to prevent accidental removal if this
        // module changes imports.
        let _ = StreamMeta::default();
    }
}
