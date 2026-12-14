use tqsdk_ipc::StreamMeta;

/// Tracks sequence continuity per stream (market data or trading).
#[derive(Debug, Default, Clone)]
pub(crate) struct StreamTracker {
    pub(crate) epoch: String,
    next: u64,
    initialized: bool,
    pub(crate) gaps: u64,
    pub(crate) duplicates: u64,
    pub(crate) epoch_changes: u64,
}

impl StreamTracker {
    pub(crate) fn observe(&mut self, meta: &StreamMeta) -> bool {
        if meta.seq == 0 {
            return true;
        }
        if !self.initialized || meta.epoch != self.epoch {
            if self.initialized && meta.epoch != self.epoch {
                self.epoch_changes = self.epoch_changes.saturating_add(1);
            }
            self.epoch = meta.epoch.clone();
            self.next = meta.seq.saturating_add(1);
            self.initialized = true;
            return true;
        }
        if meta.seq < self.next {
            self.duplicates = self.duplicates.saturating_add(1);
            return false;
        }
        if meta.seq > self.next {
            self.gaps = self.gaps.saturating_add(1);
            tracing::warn!(expected = self.next, received = meta.seq, "IPC stream gap");
        }
        self.next = meta.seq.saturating_add(1);
        true
    }

    pub(crate) fn next_seq(&self) -> u64 {
        if self.initialized { self.next } else { 0 }
    }

    pub(crate) fn is_initialized(&self) -> bool {
        self.initialized
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn stream_tracker_ignores_duplicates_and_tracks_reconnects() {
        let mut tracker = StreamTracker::default();
        assert!(tracker.observe(&StreamMeta::default()));
        assert_eq!(tracker.next_seq(), 0);

        let meta = |epoch: &str, seq: u64| StreamMeta {
            epoch: epoch.to_string(),
            seq,
        };
        assert!(tracker.observe(&meta("epoch-a", 1)));
        assert_eq!(tracker.next_seq(), 2);
        assert!(!tracker.observe(&meta("epoch-a", 1)));
        assert_eq!(tracker.duplicates, 1);
        assert!(tracker.observe(&meta("epoch-a", 0)));
        assert_eq!(tracker.next_seq(), 2);
        assert!(tracker.observe(&meta("epoch-a", 2)));
        assert_eq!(tracker.next_seq(), 3);
        assert_eq!(tracker.gaps, 0);
        assert!(tracker.observe(&meta("epoch-a", 4)));
        assert_eq!(tracker.gaps, 1);
        assert_eq!(tracker.next_seq(), 5);
        assert!(tracker.observe(&meta("epoch-b", 10)));
        assert_eq!(tracker.epoch, "epoch-b");
        assert_eq!(tracker.next_seq(), 11);
        assert_eq!(tracker.gaps, 1);
        assert_eq!(tracker.epoch_changes, 1);
    }
}
