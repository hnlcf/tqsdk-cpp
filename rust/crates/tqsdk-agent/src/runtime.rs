use std::collections::BTreeMap;
use std::fs::OpenOptions;
use std::io::Write;
#[cfg(unix)]
use std::os::unix::fs::{OpenOptionsExt, PermissionsExt};
use std::path::{Path, PathBuf};
use std::process::Stdio;
use std::sync::{Arc, RwLock};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use serde::{Deserialize, Serialize};
use tokio::process::Command;
use tokio::sync::{Mutex, watch};
use tokio::task::JoinHandle;

use crate::config::{AgentConfig, valid_id};
use crate::configgen::{render_gateway_config, validate_spec};
use crate::model::{
    AgentGatewayState, AgentGatewayStatus, AgentInfo, DeleteGatewayResponse, GatewayEndpoint,
    ManagedGatewaySpec,
};

#[derive(Debug, Default, Serialize, Deserialize)]
struct PersistedState {
    #[serde(default)]
    gateways: BTreeMap<String, ManagedGatewaySpec>,
}

struct GatewayControl {
    config_path: PathBuf,
    stop: watch::Sender<bool>,
    task: JoinHandle<()>,
}

struct AgentInner {
    desired: BTreeMap<String, ManagedGatewaySpec>,
    controls: BTreeMap<String, GatewayControl>,
    next_generation: u64,
}

pub struct AgentRuntime {
    pub config: AgentConfig,
    started_at: Instant,
    ops_lock: Mutex<()>,
    inner: Mutex<AgentInner>,
    statuses: RwLock<BTreeMap<String, AgentGatewayStatus>>,
    generations: RwLock<BTreeMap<String, u64>>,
}

impl AgentRuntime {
    pub async fn start(config: AgentConfig) -> Result<Arc<Self>, String> {
        ensure_private_dir(&config.state_dir)?;
        ensure_private_dir(&config.state_dir.join("gateways"))?;
        ensure_private_dir(&config.state_dir.join("logs"))?;
        ensure_private_dir(&config.state_dir.join("run"))?;
        ensure_private_dir(&config.state_dir.join("flows"))?;

        let persisted = load_persisted(&config.state_dir)?;
        let runtime = Arc::new(Self {
            config,
            started_at: Instant::now(),
            ops_lock: Mutex::new(()),
            inner: Mutex::new(AgentInner {
                desired: BTreeMap::new(),
                controls: BTreeMap::new(),
                next_generation: 0,
            }),
            statuses: RwLock::new(BTreeMap::new()),
            generations: RwLock::new(BTreeMap::new()),
        });

        for (id, spec) in persisted.gateways {
            if let Err(error) = runtime.recover_gateway(&id, spec).await {
                tracing::error!(%id, %error, "failed to recover managed gateway");
                runtime.insert_failed_status(&id, &error);
            }
        }
        Ok(runtime)
    }

    async fn recover_gateway(
        self: &Arc<Self>,
        id: &str,
        spec: ManagedGatewaySpec,
    ) -> Result<(), String> {
        validate_spec(&spec)?;
        self.inner
            .lock()
            .await
            .desired
            .insert(id.to_string(), spec.clone());
        let generated = render_gateway_config(&spec, &self.config.state_dir)?;
        let config_path = self
            .config
            .state_dir
            .join("gateways")
            .join(format!("{id}.toml"));
        write_private_file(&config_path, generated.toml.as_bytes())?;
        self.spawn_gateway_locked(spec, config_path, generated.endpoint, generated.config_hash)
            .await?;
        Ok(())
    }

    fn insert_failed_status(&self, id: &str, error: &str) {
        let status = AgentGatewayStatus {
            id: id.to_string(),
            state: AgentGatewayState::Failed,
            pid: None,
            config_version: 0,
            config_hash: String::new(),
            endpoint: None,
            message: error.to_string(),
            restarts: 0,
            updated_at_ms: now_ms(),
        };
        self.statuses
            .write()
            .unwrap_or_else(|error| error.into_inner())
            .insert(id.to_string(), status);
    }

    pub async fn put_gateway(
        self: &Arc<Self>,
        spec: ManagedGatewaySpec,
    ) -> Result<AgentGatewayStatus, String> {
        validate_spec(&spec)?;
        let _guard = self.ops_lock.lock().await;
        let generated = render_gateway_config(&spec, &self.config.state_dir)?;
        let config_path = self
            .config
            .state_dir
            .join("gateways")
            .join(format!("{}.toml", spec.id));
        write_private_file(&config_path, generated.toml.as_bytes())?;

        let mut inner = self.inner.lock().await;
        let mut desired = inner.desired.clone();
        desired.insert(spec.id.clone(), spec.clone());
        persist_desired(&self.config.state_dir, &desired)?;
        if let Some(old) = inner.controls.remove(&spec.id) {
            stop_control(old).await;
        }
        inner.desired = desired;
        drop(inner);

        self.spawn_gateway_locked(
            spec.clone(),
            config_path,
            generated.endpoint,
            generated.config_hash,
        )
        .await?;
        self.status(&spec.id)
            .ok_or_else(|| "gateway status missing after start".to_string())
    }

    async fn spawn_gateway_locked(
        self: &Arc<Self>,
        spec: ManagedGatewaySpec,
        config_path: PathBuf,
        endpoint: GatewayEndpoint,
        config_hash: String,
    ) -> Result<(), String> {
        let mut inner = self.inner.lock().await;
        inner.next_generation = inner.next_generation.saturating_add(1);
        let generation = inner.next_generation;
        let id = spec.id.clone();
        {
            let mut generations = self
                .generations
                .write()
                .unwrap_or_else(|error| error.into_inner());
            generations.insert(id.clone(), generation);
        }
        let initial = AgentGatewayStatus {
            id: id.clone(),
            state: AgentGatewayState::Starting,
            pid: None,
            config_version: generation,
            config_hash: config_hash.clone(),
            endpoint: Some(endpoint.clone()),
            message: String::new(),
            restarts: 0,
            updated_at_ms: now_ms(),
        };
        {
            let mut statuses = self
                .statuses
                .write()
                .unwrap_or_else(|error| error.into_inner());
            statuses.insert(id.clone(), initial);
        }
        let (stop, stop_rx) = watch::channel(false);
        let runtime = Arc::clone(self);
        let task_id = id.clone();
        let task_config_path = config_path.clone();
        let task_endpoint = endpoint.clone();
        let task_hash = config_hash.clone();
        let task = tokio::spawn(async move {
            run_supervisor(
                runtime,
                task_id,
                generation,
                task_config_path,
                task_endpoint,
                task_hash,
                stop_rx,
            )
            .await;
        });
        inner.controls.insert(
            id,
            GatewayControl {
                config_path,
                stop,
                task,
            },
        );
        Ok(())
    }

    pub async fn restart_gateway(self: &Arc<Self>, id: &str) -> Result<AgentGatewayStatus, String> {
        let spec = {
            let inner = self.inner.lock().await;
            inner
                .desired
                .get(id)
                .cloned()
                .ok_or_else(|| format!("gateway '{id}' not found"))?
        };
        self.put_gateway(spec).await
    }

    pub async fn delete_gateway(&self, id: &str) -> Result<DeleteGatewayResponse, String> {
        let _guard = self.ops_lock.lock().await;
        let mut inner = self.inner.lock().await;
        let removed_spec = inner.desired.remove(id);
        if removed_spec.is_none() && !inner.controls.contains_key(id) {
            return Err(format!("gateway '{id}' not found"));
        }
        persist_desired(&self.config.state_dir, &inner.desired)?;
        let control = inner.controls.remove(id);
        drop(inner);
        if let Some(control) = control {
            let config_path = control.config_path.clone();
            stop_control(control).await;
            let _ = std::fs::remove_file(&config_path);
        } else {
            let _ = std::fs::remove_file(
                self.config
                    .state_dir
                    .join("gateways")
                    .join(format!("{id}.toml")),
            );
        }
        self.generations
            .write()
            .unwrap_or_else(|error| error.into_inner())
            .remove(id);
        self.statuses
            .write()
            .unwrap_or_else(|error| error.into_inner())
            .remove(id);
        let _ = std::fs::remove_file(self.config.state_dir.join("run").join(format!("{id}.sock")));
        Ok(DeleteGatewayResponse {
            ok: true,
            id: id.to_string(),
        })
    }

    pub fn status(&self, id: &str) -> Option<AgentGatewayStatus> {
        self.statuses
            .read()
            .unwrap_or_else(|error| error.into_inner())
            .get(id)
            .cloned()
    }

    pub fn statuses(&self) -> Vec<AgentGatewayStatus> {
        self.statuses
            .read()
            .unwrap_or_else(|error| error.into_inner())
            .values()
            .cloned()
            .collect()
    }

    pub fn info(&self) -> AgentInfo {
        AgentInfo {
            agent_id: self.config.id.clone(),
            version: env!("CARGO_PKG_VERSION").to_string(),
            api_version: crate::model::AGENT_API_VERSION,
            gateway_bin: self.config.gateway_bin.display().to_string(),
            state_dir: self.config.state_dir.display().to_string(),
            gateways: self
                .statuses
                .read()
                .unwrap_or_else(|error| error.into_inner())
                .len(),
            uptime_ms: self.started_at.elapsed().as_millis() as u64,
        }
    }

    pub async fn shutdown(&self) {
        let controls = {
            let mut inner = self.inner.lock().await;
            std::mem::take(&mut inner.controls)
        };
        for (id, control) in controls {
            stop_control(control).await;
            self.statuses
                .write()
                .unwrap_or_else(|error| error.into_inner())
                .remove(&id);
        }
    }

    fn is_current(&self, id: &str, generation: u64) -> bool {
        self.generations
            .read()
            .unwrap_or_else(|error| error.into_inner())
            .get(id)
            .copied()
            == Some(generation)
    }

    fn set_status_if_current(&self, id: &str, generation: u64, status: AgentGatewayStatus) {
        if self.is_current(id, generation) {
            self.statuses
                .write()
                .unwrap_or_else(|error| error.into_inner())
                .insert(id.to_string(), status);
        }
    }
}

async fn stop_control(control: GatewayControl) {
    let _ = control.stop.send(true);
    let mut task = control.task;
    if tokio::time::timeout(Duration::from_secs(8), &mut task)
        .await
        .is_err()
    {
        task.abort();
        let _ = task.await;
    }
}

async fn run_supervisor(
    runtime: Arc<AgentRuntime>,
    id: String,
    generation: u64,
    config_path: PathBuf,
    endpoint: GatewayEndpoint,
    config_hash: String,
    mut stop: watch::Receiver<bool>,
) {
    let mut restarts = 0u64;
    loop {
        if *stop.borrow() {
            runtime.set_status_if_current(
                &id,
                generation,
                AgentGatewayStatus {
                    id: id.clone(),
                    state: AgentGatewayState::Stopped,
                    pid: None,
                    config_version: generation,
                    config_hash: config_hash.clone(),
                    endpoint: Some(endpoint.clone()),
                    message: String::new(),
                    restarts,
                    updated_at_ms: now_ms(),
                },
            );
            return;
        }
        let log_path = runtime
            .config
            .state_dir
            .join("logs")
            .join(format!("{id}.log"));
        let log = match open_private_append(&log_path) {
            Ok(file) => file,
            Err(error) => {
                restarts = restarts.saturating_add(1);
                runtime.set_status_if_current(
                    &id,
                    generation,
                    AgentGatewayStatus {
                        id: id.clone(),
                        state: AgentGatewayState::Failed,
                        pid: None,
                        config_version: generation,
                        config_hash: config_hash.clone(),
                        endpoint: Some(endpoint.clone()),
                        message: format!("open gateway log failed: {error}"),
                        restarts,
                        updated_at_ms: now_ms(),
                    },
                );
                if wait_restart(&mut stop, runtime.config.restart_delay).await {
                    return;
                }
                continue;
            }
        };
        let log_err = match log.try_clone() {
            Ok(file) => file,
            Err(error) => {
                tracing::warn!(%id, %error, "failed to clone gateway log handle");
                if wait_restart(&mut stop, runtime.config.restart_delay).await {
                    return;
                }
                continue;
            }
        };
        let mut command = Command::new(&runtime.config.gateway_bin);
        command
            .arg("-c")
            .arg(&config_path)
            .stdin(Stdio::null())
            .stdout(Stdio::from(log))
            .stderr(Stdio::from(log_err))
            .kill_on_drop(true);
        match command.spawn() {
            Ok(mut child) => {
                let pid = child.id();
                runtime.set_status_if_current(
                    &id,
                    generation,
                    AgentGatewayStatus {
                        id: id.clone(),
                        state: AgentGatewayState::Running,
                        pid,
                        config_version: generation,
                        config_hash: config_hash.clone(),
                        endpoint: Some(endpoint.clone()),
                        message: String::new(),
                        restarts,
                        updated_at_ms: now_ms(),
                    },
                );
                tracing::info!(%id, pid = ?pid, version = generation, "managed gateway started");
                let exit_message;
                tokio::select! {
                    changed = stop.changed() => {
                        let _ = changed;
                        terminate_child(&mut child).await;
                        runtime.set_status_if_current(
                            &id,
                            generation,
                            AgentGatewayStatus {
                                id: id.clone(),
                                state: AgentGatewayState::Stopped,
                                pid: None,
                                config_version: generation,
                                config_hash: config_hash.clone(),
                                endpoint: Some(endpoint.clone()),
                                message: String::new(),
                                restarts,
                                updated_at_ms: now_ms(),
                            },
                        );
                        tracing::info!(%id, "managed gateway stopped");
                        return;
                    }
                    result = child.wait() => {
                        exit_message = match result {
                            Ok(status) => format!("gateway exited: {status}"),
                            Err(error) => format!("gateway wait failed: {error}"),
                        };
                    }
                }
                if *stop.borrow() {
                    runtime.set_status_if_current(
                        &id,
                        generation,
                        AgentGatewayStatus {
                            id: id.clone(),
                            state: AgentGatewayState::Stopped,
                            pid: None,
                            config_version: generation,
                            config_hash: config_hash.clone(),
                            endpoint: Some(endpoint.clone()),
                            message: String::new(),
                            restarts,
                            updated_at_ms: now_ms(),
                        },
                    );
                    return;
                }
                restarts = restarts.saturating_add(1);
                tracing::warn!(%id, message = %exit_message, restarts, "managed gateway exited; restarting");
                runtime.set_status_if_current(
                    &id,
                    generation,
                    AgentGatewayStatus {
                        id: id.clone(),
                        state: AgentGatewayState::Restarting,
                        pid: None,
                        config_version: generation,
                        config_hash: config_hash.clone(),
                        endpoint: Some(endpoint.clone()),
                        message: exit_message,
                        restarts,
                        updated_at_ms: now_ms(),
                    },
                );
            }
            Err(error) => {
                restarts = restarts.saturating_add(1);
                let message = format!("spawn gateway failed: {error}");
                tracing::error!(%id, %error, "managed gateway spawn failed");
                runtime.set_status_if_current(
                    &id,
                    generation,
                    AgentGatewayStatus {
                        id: id.clone(),
                        state: AgentGatewayState::Failed,
                        pid: None,
                        config_version: generation,
                        config_hash: config_hash.clone(),
                        endpoint: Some(endpoint.clone()),
                        message,
                        restarts,
                        updated_at_ms: now_ms(),
                    },
                );
            }
        }
        if wait_restart(&mut stop, runtime.config.restart_delay).await {
            runtime.set_status_if_current(
                &id,
                generation,
                AgentGatewayStatus {
                    id: id.clone(),
                    state: AgentGatewayState::Stopped,
                    pid: None,
                    config_version: generation,
                    config_hash: config_hash.clone(),
                    endpoint: Some(endpoint.clone()),
                    message: String::new(),
                    restarts,
                    updated_at_ms: now_ms(),
                },
            );
            return;
        }
    }
}

async fn wait_restart(stop: &mut watch::Receiver<bool>, delay: Duration) -> bool {
    if *stop.borrow() {
        return true;
    }
    tokio::select! {
        changed = stop.changed() => {
            let _ = changed;
            true
        }
        _ = tokio::time::sleep(delay) => *stop.borrow(),
    }
}

async fn terminate_child(child: &mut tokio::process::Child) {
    #[cfg(unix)]
    if let Some(pid) = child.id() {
        let _ = Command::new("kill")
            .arg("-TERM")
            .arg(pid.to_string())
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .status()
            .await;
    }
    if tokio::time::timeout(Duration::from_secs(5), child.wait())
        .await
        .is_err()
    {
        let _ = child.start_kill();
        let _ = child.wait().await;
    }
}

fn load_persisted(state_dir: &Path) -> Result<PersistedState, String> {
    let path = state_dir.join("state.json");
    if !path.exists() {
        return Ok(PersistedState::default());
    }
    #[cfg(unix)]
    {
        if let Ok(metadata) = std::fs::metadata(&path)
            && metadata.permissions().mode() & 0o077 != 0
        {
            tracing::warn!(path = %path.display(), "agent state file has overly broad permissions");
        }
    }
    let text = std::fs::read_to_string(&path)
        .map_err(|error| format!("read {}: {error}", path.display()))?;
    serde_json::from_str(&text).map_err(|error| format!("parse {}: {error}", path.display()))
}

fn persist_desired(
    state_dir: &Path,
    desired: &BTreeMap<String, ManagedGatewaySpec>,
) -> Result<(), String> {
    let persisted = PersistedState {
        gateways: desired.clone(),
    };
    let text = serde_json::to_vec_pretty(&persisted)
        .map_err(|error| format!("serialize agent state: {error}"))?;
    write_private_file(&state_dir.join("state.json"), &text)
}

fn write_private_file(path: &Path, bytes: &[u8]) -> Result<(), String> {
    if let Some(parent) = path.parent() {
        ensure_private_dir(parent)?;
    }
    let temp = path.with_extension(format!("tmp.{}", std::process::id()));
    let mut options = OpenOptions::new();
    options.create(true).truncate(true).write(true);
    #[cfg(unix)]
    options.mode(0o600);
    let mut file = options
        .open(&temp)
        .map_err(|error| format!("open temp {}: {error}", temp.display()))?;
    file.write_all(bytes)
        .map_err(|error| format!("write temp {}: {error}", temp.display()))?;
    file.sync_all()
        .map_err(|error| format!("sync temp {}: {error}", temp.display()))?;
    #[cfg(unix)]
    std::fs::set_permissions(&temp, std::fs::Permissions::from_mode(0o600))
        .map_err(|error| format!("chmod temp {}: {error}", temp.display()))?;
    std::fs::rename(&temp, path).map_err(|error| format!("rename {}: {error}", path.display()))?;
    Ok(())
}

fn open_private_append(path: &Path) -> std::io::Result<std::fs::File> {
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent)?;
        #[cfg(unix)]
        {
            let _ = std::fs::set_permissions(parent, std::fs::Permissions::from_mode(0o700));
        }
    }
    let mut options = OpenOptions::new();
    options.create(true).append(true);
    #[cfg(unix)]
    options.mode(0o600);
    let file = options.open(path)?;
    #[cfg(unix)]
    {
        let _ = std::fs::set_permissions(path, std::fs::Permissions::from_mode(0o600));
    }
    Ok(file)
}

fn ensure_private_dir(path: &Path) -> Result<(), String> {
    std::fs::create_dir_all(path)
        .map_err(|error| format!("create dir {}: {error}", path.display()))?;
    #[cfg(unix)]
    std::fs::set_permissions(path, std::fs::Permissions::from_mode(0o700))
        .map_err(|error| format!("chmod dir {}: {error}", path.display()))?;
    Ok(())
}

fn now_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_millis() as u64)
        .unwrap_or(0)
}

pub fn validate_gateway_id(id: &str) -> Result<(), String> {
    if valid_id(id) {
        Ok(())
    } else {
        Err(format!("invalid gateway id '{id}'"))
    }
}
