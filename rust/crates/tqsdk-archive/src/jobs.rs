use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::io::Write;
use std::path::PathBuf;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use tokio::sync::watch;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum JobState {
    Queued,
    Running,
    Cancelled,
    Done,
    Failed,
    Interrupted,
}

impl JobState {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Queued => "queued",
            Self::Running => "running",
            Self::Cancelled => "cancelled",
            Self::Done => "done",
            Self::Failed => "failed",
            Self::Interrupted => "interrupted",
        }
    }

    pub fn is_terminal(self) -> bool {
        matches!(
            self,
            Self::Cancelled | Self::Done | Self::Failed | Self::Interrupted
        )
    }

    pub fn is_active(self) -> bool {
        matches!(self, Self::Queued | Self::Running)
    }
}

#[derive(Debug, Clone, Serialize, Deserialize, Default)]
pub struct JobProgress {
    #[serde(default)]
    pub completed: usize,
    #[serde(default)]
    pub total: usize,
    #[serde(default)]
    pub bars: usize,
    #[serde(default)]
    pub current: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct JobRecord {
    pub id: String,
    pub kind: String,
    pub state: JobState,
    #[serde(default)]
    pub params: Value,
    #[serde(default)]
    pub message: String,
    #[serde(default)]
    pub progress: JobProgress,
    #[serde(default)]
    pub created_ns: i64,
    #[serde(default)]
    pub updated_ns: i64,
}

impl JobRecord {
    fn to_value(&self) -> Value {
        serde_json::to_value(self).unwrap_or_else(|_| json!({}))
    }
}

#[derive(Clone)]
pub struct JobStore {
    inner: Arc<Mutex<BTreeMap<String, JobRecord>>>,
    cancelled: Arc<watch::Sender<BTreeSet<String>>>,
    seq: Arc<AtomicU64>,
    path: Option<PathBuf>,
}

impl Default for JobStore {
    fn default() -> Self {
        Self::with_optional_path(None)
    }
}

impl JobStore {
    pub fn with_path(path: PathBuf) -> Self {
        Self::with_optional_path(Some(path))
    }

    fn with_optional_path(path: Option<PathBuf>) -> Self {
        let mut jobs = BTreeMap::new();
        let mut max_seq = 0u64;
        if let Some(path) = &path
            && let Ok(text) = fs::read_to_string(path)
        {
            match serde_json::from_str::<Value>(&text) {
                Ok(value) => {
                    max_seq = value.get("seq").and_then(Value::as_u64).unwrap_or(0);
                    let list = value
                        .get("jobs")
                        .and_then(Value::as_array)
                        .cloned()
                        .or_else(|| value.as_array().cloned())
                        .unwrap_or_default();
                    for job_value in list {
                        match serde_json::from_value::<JobRecord>(job_value) {
                            Ok(mut job) => {
                                if let Some(seq) = job
                                    .id
                                    .strip_prefix("job-")
                                    .and_then(|value| value.parse::<u64>().ok())
                                {
                                    max_seq = max_seq.max(seq);
                                }
                                if job.state.is_active() {
                                    job.state = JobState::Interrupted;
                                    job.message =
                                        "archive restarted before the job completed".to_string();
                                }
                                job.updated_ns = now_ns();
                                jobs.insert(job.id.clone(), job);
                            }
                            Err(error) => {
                                tracing::warn!(
                                    path = %path.display(),
                                    %error,
                                    "skipping invalid persisted job"
                                );
                            }
                        }
                    }
                }
                Err(error) => {
                    tracing::warn!(path = %path.display(), %error, "archive jobs file is invalid");
                }
            }
        }
        let (cancelled, _) = watch::channel(BTreeSet::new());
        let store = Self {
            inner: Arc::new(Mutex::new(jobs)),
            cancelled: Arc::new(cancelled),
            seq: Arc::new(AtomicU64::new(max_seq)),
            path,
        };
        store.persist();
        store
    }

    pub fn create(&self, kind: &str, params: Value) -> Value {
        let id = format!("job-{}", self.seq.fetch_add(1, Ordering::Relaxed) + 1);
        let now = now_ns();
        let record = JobRecord {
            id: id.clone(),
            kind: kind.to_string(),
            state: JobState::Queued,
            params,
            message: String::new(),
            progress: JobProgress::default(),
            created_ns: now,
            updated_ns: now,
        };
        let value = record.to_value();
        {
            let mut jobs = self.inner.lock().expect("job store");
            jobs.insert(id, record);
            self.persist_locked(&jobs);
        }
        value
    }

    pub fn update(&self, id: &str, state: JobState, message: &str) -> bool {
        let mut jobs = self.inner.lock().expect("job store");
        let Some(job) = jobs.get_mut(id) else {
            return false;
        };
        job.state = state;
        job.message = message.to_string();
        job.updated_ns = now_ns();
        self.persist_locked(&jobs);
        true
    }

    pub fn progress(&self, id: &str, completed: usize, total: usize, bars: usize, current: &str) {
        let mut jobs = self.inner.lock().expect("job store");
        let Some(job) = jobs.get_mut(id) else {
            return;
        };
        if !job.state.is_active() {
            return;
        }
        job.state = JobState::Running;
        job.progress = JobProgress {
            completed,
            total,
            bars,
            current: current.to_string(),
        };
        job.updated_ns = now_ns();
        self.persist_locked(&jobs);
    }

    pub fn cancel(&self, id: &str) -> bool {
        let mut cancelled = self.cancelled.borrow().clone();
        // Fast path: unknown job id.
        if self.get(id).is_none() {
            return false;
        }
        {
            let mut jobs = self.inner.lock().expect("job store");
            let Some(job) = jobs.get_mut(id) else {
                return false;
            };
            if job.state.is_terminal() && job.state != JobState::Cancelled {
                return false;
            }
            job.state = JobState::Cancelled;
            job.message = "cancel requested".to_string();
            job.updated_ns = now_ns();
            self.persist_locked(&jobs);
        }
        cancelled.insert(id.to_string());
        self.cancelled.send_replace(cancelled);
        true
    }

    pub fn is_cancelled(&self, id: &str) -> bool {
        self.cancelled.borrow().contains(id)
    }

    /// Sleep for `duration`, returning `false` immediately when this job is
    /// cancelled (or `true` when the full delay elapsed).
    pub async fn sleep_cancellable(&self, id: &str, duration: Duration) -> bool {
        if self.is_cancelled(id) {
            return false;
        }
        let mut receiver = self.cancelled.subscribe();
        if receiver.borrow().contains(id) {
            return false;
        }
        let deadline = tokio::time::Instant::now() + duration;
        loop {
            match tokio::time::timeout_at(deadline, receiver.changed()).await {
                Err(_) => return true,
                Ok(Ok(())) => {
                    if receiver.borrow().contains(id) {
                        return false;
                    }
                }
                Ok(Err(_)) => return true,
            }
        }
    }

    pub fn get(&self, id: &str) -> Option<Value> {
        self.inner
            .lock()
            .expect("job store")
            .get(id)
            .map(JobRecord::to_value)
    }

    pub fn record(&self, id: &str) -> Option<JobRecord> {
        self.inner.lock().expect("job store").get(id).cloned()
    }

    pub fn list(&self) -> Vec<Value> {
        self.inner
            .lock()
            .expect("job store")
            .values()
            .map(JobRecord::to_value)
            .collect()
    }

    fn persist(&self) {
        let jobs = self.inner.lock().expect("job store");
        self.persist_locked(&jobs);
    }

    fn persist_locked(&self, jobs: &BTreeMap<String, JobRecord>) {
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
            "jobs": jobs.values().map(JobRecord::to_value).collect::<Vec<_>>(),
        });
        let temporary = path.with_extension(format!("tmp.{}.{}", std::process::id(), now_ns()));
        let write_result = (|| -> std::io::Result<()> {
            let mut options = fs::OpenOptions::new();
            options.write(true).create_new(true).truncate(true);
            #[cfg(unix)]
            {
                use std::os::unix::fs::OpenOptionsExt;
                options.mode(0o600);
            }
            let mut file = options.open(&temporary)?;
            file.write_all(value.to_string().as_bytes())?;
            file.sync_all()?;
            Ok(())
        })();
        if let Err(error) = write_result {
            tracing::warn!(path = %temporary.display(), %error, "write jobs file failed");
            let _ = fs::remove_file(&temporary);
            return;
        }
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            let _ = fs::set_permissions(&temporary, fs::Permissions::from_mode(0o600));
        }
        if let Err(error) = fs::rename(&temporary, path) {
            tracing::warn!(path = %path.display(), %error, "replace jobs file failed");
            let _ = fs::remove_file(&temporary);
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
        jobs.update(&id, JobState::Running, "");
        jobs.progress(&id, 3, 10, 1234, "SHFE.rb2701");
        drop(jobs);
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            let mode = fs::metadata(&path).expect("metadata").permissions().mode() & 0o777;
            assert_eq!(mode, 0o600);
        }

        let restored = JobStore::with_path(path.clone());
        let job = restored.get(&id).expect("restored job");
        assert_eq!(job["state"], "interrupted");
        assert_eq!(job["progress"]["completed"], 3);
        assert_eq!(job["progress"]["current"], "SHFE.rb2701");
        let next = restored.create("backfill", json!({}));
        assert_eq!(next["id"], "job-2");
        std::fs::remove_file(path).ok();
    }

    #[tokio::test]
    async fn cancellable_sleep_wakes_on_cancel() {
        let jobs = JobStore::default();
        let job = jobs.create("backfill", json!({}));
        let id = job["id"].as_str().expect("id").to_string();
        let clone = jobs.clone();
        let task_id = id.clone();
        let task = tokio::spawn(async move {
            clone
                .sleep_cancellable(&task_id, Duration::from_secs(60))
                .await
        });
        tokio::time::sleep(Duration::from_millis(10)).await;
        assert!(jobs.cancel(&id));
        let completed = tokio::time::timeout(Duration::from_millis(100), task)
            .await
            .expect("cancel wake")
            .expect("join");
        assert!(!completed);
    }
}
