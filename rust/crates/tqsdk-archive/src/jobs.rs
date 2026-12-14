use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::path::PathBuf;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};

use serde_json::{Value, json};

#[derive(Clone, Default)]
pub struct JobStore {
    inner: Arc<Mutex<BTreeMap<String, Value>>>,
    cancelled: Arc<Mutex<BTreeSet<String>>>,
    seq: Arc<AtomicU64>,
    path: Option<PathBuf>,
}

impl JobStore {
    pub fn with_path(path: PathBuf) -> Self {
        let mut jobs = BTreeMap::new();
        let mut max_seq = 0u64;
        if let Ok(text) = fs::read_to_string(&path) {
            match serde_json::from_str::<Value>(&text) {
                Ok(value) => {
                    let list = value
                        .get("jobs")
                        .and_then(Value::as_array)
                        .cloned()
                        .or_else(|| value.as_array().cloned())
                        .unwrap_or_default();
                    for mut job in list {
                        let Some(id) = job.get("id").and_then(Value::as_str).map(str::to_string)
                        else {
                            continue;
                        };
                        if let Some(seq) = id
                            .strip_prefix("job-")
                            .and_then(|value| value.parse::<u64>().ok())
                        {
                            max_seq = max_seq.max(seq);
                        }
                        if matches!(
                            job.get("state").and_then(Value::as_str),
                            Some("queued" | "running")
                        ) {
                            job["state"] = json!("interrupted");
                            job["message"] = json!("archive restarted before the job completed");
                        }
                        job["updated_ns"] = json!(now_ns());
                        jobs.insert(id, job);
                    }
                }
                Err(error) => {
                    tracing::warn!(path = %path.display(), %error, "archive jobs file is invalid");
                }
            }
        }
        let store = Self {
            inner: Arc::new(Mutex::new(jobs)),
            cancelled: Arc::new(Mutex::new(BTreeSet::new())),
            seq: Arc::new(AtomicU64::new(max_seq)),
            path: Some(path),
        };
        store.persist();
        store
    }

    pub fn create(&self, kind: &str, params: Value) -> Value {
        let id = format!("job-{}", self.seq.fetch_add(1, Ordering::Relaxed) + 1);
        let job = json!({
            "id": id,
            "kind": kind,
            "state": "queued",
            "params": params,
            "message": "",
            "progress": {
                "completed": 0,
                "total": 0,
                "bars": 0,
                "current": "",
            },
            "created_ns": now_ns(),
            "updated_ns": now_ns(),
        });
        {
            let mut jobs = self.inner.lock().expect("job store");
            jobs.insert(id.clone(), job.clone());
            self.persist_locked(&jobs);
        }
        job
    }

    pub fn update(&self, id: &str, state: &str, message: &str) {
        let mut jobs = self.inner.lock().expect("job store");
        if let Some(job) = jobs.get_mut(id) {
            job["state"] = json!(state);
            job["message"] = json!(message);
            job["updated_ns"] = json!(now_ns());
            self.persist_locked(&jobs);
        }
    }

    pub fn progress(&self, id: &str, completed: usize, total: usize, bars: usize, current: &str) {
        let mut jobs = self.inner.lock().expect("job store");
        if let Some(job) = jobs.get_mut(id) {
            if !matches!(
                job.get("state").and_then(Value::as_str),
                Some("queued" | "running")
            ) {
                return;
            }
            job["state"] = json!("running");
            job["progress"] = json!({
                "completed": completed,
                "total": total,
                "bars": bars,
                "current": current,
            });
            job["updated_ns"] = json!(now_ns());
            self.persist_locked(&jobs);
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

    fn persist(&self) {
        let jobs = self.inner.lock().expect("job store");
        self.persist_locked(&jobs);
    }

    fn persist_locked(&self, jobs: &BTreeMap<String, Value>) {
        let Some(path) = &self.path else {
            return;
        };
        if let Some(parent) = path.parent()
            && !parent.as_os_str().is_empty()
            && let Err(error) = fs::create_dir_all(parent)
        {
            tracing::warn!(path = %path.display(), %error, "create jobs directory failed");
            return;
        }
        let value = json!({
            "seq": self.seq.load(Ordering::Relaxed),
            "jobs": jobs.values().cloned().collect::<Vec<_>>(),
        });
        let temporary = path.with_extension("tmp");
        if let Err(error) = fs::write(&temporary, value.to_string()) {
            tracing::warn!(path = %path.display(), %error, "write jobs file failed");
            return;
        }
        if let Err(error) = fs::rename(&temporary, path) {
            tracing::warn!(path = %path.display(), %error, "replace jobs file failed");
        }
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

    #[test]
    fn jobs_survive_restart_and_running_jobs_become_interrupted() {
        let path = std::env::temp_dir().join(format!(
            "tqsdk-jobs-{}-{}.json",
            std::process::id(),
            now_ns()
        ));
        let jobs = JobStore::with_path(path.clone());
        let job = jobs.create("backfill", json!({"symbol": ["SHFE.rb2701"]}));
        let id = job["id"].as_str().expect("job id").to_string();
        jobs.update(&id, "running", "");
        jobs.progress(&id, 3, 10, 1234, "SHFE.rb2701");
        drop(jobs);

        let restored = JobStore::with_path(path.clone());
        let job = restored.get(&id).expect("restored job");
        assert_eq!(job["state"], "interrupted");
        assert_eq!(job["progress"]["completed"], 3);
        assert_eq!(job["progress"]["current"], "SHFE.rb2701");
        let next = restored.create("backfill", json!({}));
        assert_eq!(next["id"], "job-2");
        std::fs::remove_file(path).ok();
    }
}
