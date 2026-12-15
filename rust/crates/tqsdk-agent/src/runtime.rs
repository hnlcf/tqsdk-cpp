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

use crate::config::{AgentConfig, AgentSupervision, valid_id};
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
        cleanup_stale_processes(&config.state_dir).await;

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
        let _ = std::fs::remove_file(pid_file_path(&self.config.state_dir, id));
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
    if runtime.config.supervision == AgentSupervision::Systemd {
        run_systemd_supervisor(
            runtime,
            id,
            generation,
            config_path,
            endpoint,
            config_hash,
            stop,
        )
        .await;
        return;
    }
    let mut restarts = 0u64;
    loop {
        if *stop.borrow() {
            remove_pid_file(&runtime.config.state_dir, &id);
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
        remove_stale_socket(&runtime.config.state_dir, &id, &endpoint);
        let log_path = runtime
            .config
            .state_dir
            .join("logs")
            .join(format!("{id}.log"));
        if let Err(error) = rotate_log_if_needed(
            &log_path,
            runtime.config.log_max_bytes,
            runtime.config.log_keep_files,
        ) {
            tracing::warn!(%id, %error, "rotate gateway log failed");
        }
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
                if let Some(pid) = pid {
                    let _ = write_private_file(
                        &pid_file_path(&runtime.config.state_dir, &id),
                        format!("{pid}\n").as_bytes(),
                    );
                }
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
                        remove_pid_file(&runtime.config.state_dir, &id);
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
                remove_pid_file(&runtime.config.state_dir, &id);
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

#[allow(clippy::too_many_arguments)]
async fn run_systemd_supervisor(
    runtime: Arc<AgentRuntime>,
    id: String,
    generation: u64,
    config_path: PathBuf,
    endpoint: GatewayEndpoint,
    config_hash: String,
    mut stop: watch::Receiver<bool>,
) {
    let unit = systemd_unit_name(&id);
    let log_path = runtime
        .config
        .state_dir
        .join("logs")
        .join(format!("{id}.log"));
    let mut restarts = 0u64;
    loop {
        if *stop.borrow() {
            stop_systemd_unit(&unit).await;
            remove_pid_file(&runtime.config.state_dir, &id);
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
        if let Err(error) = rotate_log_if_needed(
            &log_path,
            runtime.config.log_max_bytes,
            runtime.config.log_keep_files,
        ) {
            tracing::warn!(%id, %error, "rotate gateway log failed");
        }
        let _ = systemctl_output(&["reset-failed", &unit]).await;
        runtime.set_status_if_current(
            &id,
            generation,
            AgentGatewayStatus {
                id: id.clone(),
                state: AgentGatewayState::Starting,
                pid: None,
                config_version: generation,
                config_hash: config_hash.clone(),
                endpoint: Some(endpoint.clone()),
                message: String::new(),
                restarts,
                updated_at_ms: now_ms(),
            },
        );
        let cwd = std::env::current_dir().unwrap_or_else(|_| PathBuf::from("."));
        let mut command = Command::new("systemd-run");
        command
            .arg("--user")
            .arg("--quiet")
            .arg("--collect")
            .arg(format!("--unit={unit}"))
            .arg(format!("--property=WorkingDirectory={}", cwd.display()))
            .arg(format!(
                "--property=StandardOutput=append:{}",
                log_path.display()
            ))
            .arg(format!(
                "--property=StandardError=append:{}",
                log_path.display()
            ));
        if let Ok(value) = std::env::var("LD_LIBRARY_PATH")
            && !value.is_empty()
        {
            command.arg(format!("--setenv=LD_LIBRARY_PATH={value}"));
        }
        if let Ok(value) = std::env::var("RUST_LOG")
            && !value.is_empty()
        {
            command.arg(format!("--setenv=RUST_LOG={value}"));
        }
        let output = command
            .arg("--")
            .arg(&runtime.config.gateway_bin)
            .arg("-c")
            .arg(&config_path)
            .stdin(Stdio::null())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .output()
            .await;
        let start_error = match output {
            Ok(output) if output.status.success() => None,
            Ok(output) => Some(format!(
                "systemd-run failed: {} {}",
                output.status,
                String::from_utf8_lossy(&output.stderr).trim()
            )),
            Err(error) => Some(format!("systemd-run unavailable: {error}")),
        };
        if let Some(message) = start_error {
            restarts = restarts.saturating_add(1);
            tracing::error!(%id, message = %message, "systemd gateway start failed");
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
            if wait_restart(&mut stop, runtime.config.restart_delay).await {
                stop_systemd_unit(&unit).await;
                remove_pid_file(&runtime.config.state_dir, &id);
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
            continue;
        }
        tokio::time::sleep(Duration::from_millis(250)).await;
        let pid = systemd_main_pid(&unit).await;
        if let Some(pid) = pid {
            let _ = write_private_file(
                &pid_file_path(&runtime.config.state_dir, &id),
                format!("{pid}\n").as_bytes(),
            );
        }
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
        tracing::info!(%id, unit = %unit, pid = ?pid, version = generation, "managed gateway started via systemd");
        loop {
            tokio::select! {
                changed = stop.changed() => {
                    let _ = changed;
                    stop_systemd_unit(&unit).await;
                    remove_pid_file(&runtime.config.state_dir, &id);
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
                    tracing::info!(%id, unit = %unit, "systemd managed gateway stopped");
                    return;
                }
                _ = tokio::time::sleep(Duration::from_millis(500)) => {}
            }
            if !systemd_unit_active(&unit).await {
                break;
            }
        }
        remove_pid_file(&runtime.config.state_dir, &id);
        restarts = restarts.saturating_add(1);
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
                message: "systemd unit exited; restarting".to_string(),
                restarts,
                updated_at_ms: now_ms(),
            },
        );
        if wait_restart(&mut stop, runtime.config.restart_delay).await {
            stop_systemd_unit(&unit).await;
            remove_pid_file(&runtime.config.state_dir, &id);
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

fn systemd_unit_name(id: &str) -> String {
    let safe: String = id
        .chars()
        .map(|ch| {
            if ch.is_ascii_alphanumeric() || ch == '-' || ch == '_' {
                ch
            } else {
                '-'
            }
        })
        .collect();
    format!("tqsdk-gw-{safe}")
}

async fn systemctl_output(args: &[&str]) -> Option<String> {
    let output = Command::new("systemctl")
        .arg("--user")
        .args(args)
        .stdin(Stdio::null())
        .output()
        .await
        .ok()?;
    if !output.status.success() {
        return None;
    }
    Some(String::from_utf8_lossy(&output.stdout).trim().to_string())
}

async fn systemd_unit_active(unit: &str) -> bool {
    Command::new("systemctl")
        .args(["--user", "is-active", "--quiet", unit])
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .status()
        .await
        .map(|status| status.success())
        .unwrap_or(false)
}

async fn systemd_main_pid(unit: &str) -> Option<u32> {
    systemctl_output(&["show", "-p", "MainPID", "--value", unit])
        .await
        .and_then(|value| value.trim().parse::<u32>().ok())
        .filter(|pid| *pid > 0)
}

async fn stop_systemd_unit(unit: &str) {
    let _ = Command::new("systemctl")
        .args(["--user", "stop", unit])
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .status()
        .await;
    let _ = Command::new("systemctl")
        .args(["--user", "reset-failed", unit])
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .status()
        .await;
}

fn pid_file_path(state_dir: &Path, id: &str) -> PathBuf {
    state_dir.join("run").join(format!("{id}.pid"))
}

fn remove_pid_file(state_dir: &Path, id: &str) {
    let _ = std::fs::remove_file(pid_file_path(state_dir, id));
}

fn remove_stale_socket(state_dir: &Path, id: &str, endpoint: &GatewayEndpoint) {
    if endpoint.transport == "uds" {
        if let Some(socket) = &endpoint.socket {
            let _ = std::fs::remove_file(socket);
        }
        let _ = std::fs::remove_file(state_dir.join("run").join(format!("{id}.sock")));
    }
}

fn process_running(pid: u32) -> bool {
    let Ok(stat) = std::fs::read_to_string(format!("/proc/{pid}/stat")) else {
        return false;
    };
    let Some((_, rest)) = stat.rsplit_once(')') else {
        return true;
    };
    !matches!(rest.split_whitespace().next(), Some("Z" | "X"))
}

async fn cleanup_stale_processes(state_dir: &Path) {
    let run_dir = state_dir.join("run");
    let Ok(entries) = std::fs::read_dir(&run_dir) else {
        return;
    };
    let paths: Vec<PathBuf> = entries.flatten().map(|entry| entry.path()).collect();
    for path in &paths {
        if path.extension().and_then(|value| value.to_str()) != Some("pid") {
            continue;
        }
        let Some(id) = path.file_stem().and_then(|value| value.to_str()) else {
            continue;
        };
        if let Ok(text) = std::fs::read_to_string(path)
            && let Ok(pid) = text.trim().parse::<u32>()
        {
            let expected = state_dir
                .join("gateways")
                .join(format!("{id}.toml"))
                .display()
                .to_string();
            // A just-spawned gateway may not have exec'd yet when the agent
            // starts; retry briefly so its /proc cmdline becomes readable.
            let mut cmdline = String::new();
            for attempt in 0..10 {
                cmdline = std::fs::read(format!("/proc/{pid}/cmdline"))
                    .map(|bytes| String::from_utf8_lossy(&bytes).replace('\0', " "))
                    .unwrap_or_default();
                if !cmdline.is_empty() {
                    break;
                }
                if attempt < 9 {
                    tokio::time::sleep(Duration::from_millis(20)).await;
                }
            }
            if !expected.is_empty() && cmdline.contains(&expected) {
                tracing::warn!(%id, pid, "terminating stale gateway process from previous agent run");
                let _ = Command::new("kill")
                    .args(["-TERM", &pid.to_string()])
                    .stdin(Stdio::null())
                    .stdout(Stdio::null())
                    .stderr(Stdio::null())
                    .status()
                    .await;
                for _ in 0..30 {
                    if !process_running(pid) {
                        break;
                    }
                    tokio::time::sleep(Duration::from_millis(50)).await;
                }
                if process_running(pid) {
                    let _ = Command::new("kill")
                        .args(["-KILL", &pid.to_string()])
                        .stdin(Stdio::null())
                        .stdout(Stdio::null())
                        .stderr(Stdio::null())
                        .status()
                        .await;
                }
            }
        }
        let _ = std::fs::remove_file(path);
    }
    for path in &paths {
        if path.extension().and_then(|value| value.to_str()) == Some("sock") {
            let _ = std::fs::remove_file(path);
        }
    }
}

fn rotate_log_if_needed(path: &Path, max_bytes: u64, keep_files: usize) -> std::io::Result<()> {
    if max_bytes == 0 || !path.exists() {
        return Ok(());
    }
    let size = std::fs::metadata(path)?.len();
    if size < max_bytes {
        return Ok(());
    }
    if keep_files == 0 {
        let _ = std::fs::remove_file(path);
        return Ok(());
    }
    for index in (1..=keep_files).rev() {
        let target = rotated_log_path(path, index);
        let source = if index == 1 {
            path.to_path_buf()
        } else {
            rotated_log_path(path, index - 1)
        };
        if source.exists() {
            let _ = std::fs::remove_file(&target);
            std::fs::rename(&source, &target)?;
        }
    }
    Ok(())
}

fn rotated_log_path(path: &Path, index: usize) -> PathBuf {
    let mut value = path.as_os_str().to_os_string();
    value.push(format!(".{index}"));
    PathBuf::from(value)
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

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rotates_gateway_logs_and_keeps_requested_generations() {
        let dir = std::env::temp_dir().join(format!(
            "tqsdk-agent-rotate-{}-{}",
            std::process::id(),
            now_ms()
        ));
        std::fs::create_dir_all(&dir).expect("temp dir");
        let log = dir.join("gw.log");
        std::fs::write(&log, b"first-generation").expect("write log");
        rotate_log_if_needed(&log, 4, 2).expect("rotate");
        assert!(!log.exists());
        assert_eq!(
            std::fs::read(dir.join("gw.log.1")).expect("gen1"),
            b"first-generation"
        );
        std::fs::write(&log, b"second-generation").expect("write log2");
        rotate_log_if_needed(&log, 4, 2).expect("rotate2");
        assert_eq!(
            std::fs::read(dir.join("gw.log.1")).expect("gen1"),
            b"second-generation"
        );
        assert_eq!(
            std::fs::read(dir.join("gw.log.2")).expect("gen2"),
            b"first-generation"
        );
        let _ = std::fs::remove_dir_all(dir);
    }

    #[test]
    fn systemd_unit_names_are_sanitized() {
        assert_eq!(systemd_unit_name("ctp.a-td_1"), "tqsdk-gw-ctp-a-td_1");
    }
}
