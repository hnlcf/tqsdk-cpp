use std::collections::{BTreeMap, BTreeSet};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};

use serde_json::{Value, json};

#[derive(Clone, Default)]
pub struct JobStore {
    inner: Arc<Mutex<BTreeMap<String, Value>>>,
    cancelled: Arc<Mutex<BTreeSet<String>>>,
    seq: Arc<AtomicU64>,
}

impl JobStore {
    pub fn create(&self, kind: &str, params: Value) -> Value {
        let id = format!("job-{}", self.seq.fetch_add(1, Ordering::Relaxed) + 1);
        let job = json!({
            "id": id,
            "kind": kind,
            "state": "queued",
            "params": params,
            "message": "",
            "created_ns": now_ns(),
            "updated_ns": now_ns(),
        });
        self.inner
            .lock()
            .expect("job store")
            .insert(id.clone(), job.clone());
        job
    }

    pub fn update(&self, id: &str, state: &str, message: &str) {
        if let Some(job) = self.inner.lock().expect("job store").get_mut(id) {
            job["state"] = json!(state);
            job["message"] = json!(message);
            job["updated_ns"] = json!(now_ns());
        }
    }

    pub fn cancel(&self, id: &str) -> bool {
        if self.get(id).is_none() {
            return false;
        }
        self.cancelled
            .lock()
            .expect("job cancellations")
            .insert(id.to_string());
        self.update(id, "cancelled", "cancel requested");
        true
    }

    pub fn is_cancelled(&self, id: &str) -> bool {
        self.cancelled
            .lock()
            .expect("job cancellations")
            .contains(id)
    }

    pub fn get(&self, id: &str) -> Option<Value> {
        self.inner.lock().expect("job store").get(id).cloned()
    }

    pub fn list(&self) -> Vec<Value> {
        self.inner
            .lock()
            .expect("job store")
            .values()
            .cloned()
            .collect()
    }
}

fn now_ns() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|duration| duration.as_nanos() as i64)
        .unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn cancellation_is_sticky_and_visible() {
        let jobs = JobStore::default();
        let job = jobs.create("backfill", json!({"symbol": ["SHFE.rb2701"]}));
        let id = job["id"].as_str().expect("job id");
        assert!(!jobs.is_cancelled(id));
        assert!(jobs.cancel(id));
        assert!(jobs.is_cancelled(id));
        assert_eq!(jobs.get(id).expect("job")["state"], "cancelled");
        assert!(!jobs.cancel("missing"));
    }
}
