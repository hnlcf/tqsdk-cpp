use crate::supervisor::{RuntimeStatus, Supervisor, SupervisorError};
use serde::{Deserialize, Serialize};
use std::fs;
use std::path::{Path, PathBuf};
use tauri::{AppHandle, Manager};

#[derive(Debug, Clone, Serialize)]
pub struct BootstrapResponse {
    pub mode: String,
    pub api_base: String,
    pub token: String,
    pub runtime: RuntimeStatus,
}

#[derive(Debug, thiserror::Error)]
pub enum BootstrapError {
    #[error("tauri path: {0}")]
    Path(String),
    #[error("config override does not exist: {0}")]
    Config(String),
    #[error("invalid remote node configuration: {0}")]
    Remote(String),
    #[error(transparent)]
    Supervisor(#[from] SupervisorError),
}

#[derive(Debug, Clone, Deserialize)]
struct RemoteFile {
    #[serde(default)]
    mode: Option<String>,
    #[serde(default, alias = "url")]
    api_base: Option<String>,
    #[serde(default)]
    token: String,
    #[serde(default)]
    token_env: Option<String>,
}

#[derive(Debug, Clone)]
struct RemoteRuntimeConfig {
    api_base: String,
    token: String,
    log_dir: PathBuf,
}

enum RuntimeHandle {
    Local(Supervisor),
    Remote(RemoteRuntimeConfig),
}

pub struct StartedRuntime {
    handle: RuntimeHandle,
}

impl StartedRuntime {
    pub fn response(&mut self) -> BootstrapResponse {
        match &mut self.handle {
            RuntimeHandle::Local(supervisor) => BootstrapResponse {
                mode: "local".into(),
                api_base: supervisor.api_base(),
                token: supervisor.token().to_string(),
                runtime: supervisor.status(),
            },
            RuntimeHandle::Remote(remote) => BootstrapResponse {
                mode: "remote".into(),
                api_base: remote.api_base.clone(),
                token: remote.token.clone(),
                runtime: RuntimeStatus {
                    mode: "remote".into(),
                    api_base: remote.api_base.clone(),
                    http_port: 0,
                    ipc_port: 0,
                    gw_pid: None,
                    node_pid: None,
                    phase: "remote-configured".into(),
                    expected_disconnect: false,
                    log_dir: remote.log_dir.display().to_string(),
                },
            },
        }
    }

    pub fn shutdown(&mut self) {
        if let RuntimeHandle::Local(supervisor) = &mut self.handle {
            supervisor.shutdown();
        }
    }
}

fn desktop_config_override() -> Option<PathBuf> {
    std::env::var_os("TQSDK_DESKTOP_CONFIG_DIR")
        .filter(|value| !value.is_empty())
        .map(PathBuf::from)
}

fn env_nonempty(name: &str) -> Option<String> {
    std::env::var(name)
        .ok()
        .map(|value| value.trim().to_string())
        .filter(|value| !value.is_empty())
}

fn normalize_remote_url(raw: &str) -> Result<String, BootstrapError> {
    let value = raw.trim().trim_end_matches('/');
    if value.is_empty()
        || !(value.starts_with("http://") || value.starts_with("https://"))
        || value.chars().any(char::is_whitespace)
        || value.contains('@')
        || value.contains('?')
        || value.contains('#')
    {
        return Err(BootstrapError::Remote(format!(
            "expected an http(s) base URL without credentials/query: {raw}"
        )));
    }
    let rest = value
        .split_once("://")
        .map(|(_, rest)| rest)
        .unwrap_or_default();
    if rest.is_empty() || rest.starts_with('/') {
        return Err(BootstrapError::Remote(format!("missing host: {raw}")));
    }
    Ok(value.to_string())
}

fn remote_token(file: Option<&RemoteFile>) -> Result<String, BootstrapError> {
    if let Some(file) = file {
        if let Some(name) = file.token_env.as_deref().filter(|name| !name.is_empty()) {
            return std::env::var(name).map_err(|_| {
                BootstrapError::Remote(format!("token_env {name} is not set"))
            });
        }
        if !file.token.trim().is_empty() {
            return Ok(file.token.trim().to_string());
        }
    }
    Ok(env_nonempty("TQSDK_NODE_TOKEN").unwrap_or_default())
}

fn remote_config_path(data_dir: &Path) -> PathBuf {
    env_nonempty("TQSDK_DESKTOP_CONNECTION_FILE")
        .map(PathBuf::from)
        .unwrap_or_else(|| data_dir.join("connection.json"))
}

/// Resolve remote mode from environment first, then `<app-data>/connection.json`.
///
/// Example connection.json:
/// `{"mode":"remote","api_base":"http://10.0.0.8:18081","token_env":"TQSDK_REMOTE_TOKEN"}`
fn load_remote_config(data_dir: &Path) -> Result<Option<RemoteRuntimeConfig>, BootstrapError> {
    let log_dir = data_dir.join("logs");
    fs::create_dir_all(&log_dir).map_err(|error| BootstrapError::Path(error.to_string()))?;

    if let Some(url) = env_nonempty("TQSDK_NODE_URL") {
        return Ok(Some(RemoteRuntimeConfig {
            api_base: normalize_remote_url(&url)?,
            token: remote_token(None)?,
            log_dir,
        }));
    }

    let path = remote_config_path(data_dir);
    if !path.is_file() {
        return Ok(None);
    }
    let text = fs::read_to_string(&path).map_err(|error| {
        BootstrapError::Remote(format!("cannot read {}: {error}", path.display()))
    })?;
    let file: RemoteFile = serde_json::from_str(&text).map_err(|error| {
        BootstrapError::Remote(format!("cannot parse {}: {error}", path.display()))
    })?;
    let mode = file.mode.as_deref().unwrap_or("remote");
    if mode == "local" {
        return Ok(None);
    }
    if mode != "remote" {
        return Err(BootstrapError::Remote(format!(
            "{}: mode must be local or remote, got {mode}",
            path.display()
        )));
    }
    let raw_url = file.api_base.as_deref().ok_or_else(|| {
        BootstrapError::Remote(format!("{}: missing api_base", path.display()))
    })?;
    Ok(Some(RemoteRuntimeConfig {
        api_base: normalize_remote_url(raw_url)?,
        token: remote_token(Some(&file))?,
        log_dir,
    }))
}

pub fn start_runtime(app: &AppHandle) -> Result<StartedRuntime, BootstrapError> {
    let data_dir = app
        .path()
        .app_data_dir()
        .map_err(|error| BootstrapError::Path(error.to_string()))?;
    fs::create_dir_all(&data_dir).map_err(|error| BootstrapError::Path(error.to_string()))?;

    if let Some(remote) = load_remote_config(&data_dir)? {
        return Ok(StartedRuntime {
            handle: RuntimeHandle::Remote(remote),
        });
    }

    let resource_dir = app
        .path()
        .resource_dir()
        .map_err(|error| BootstrapError::Path(error.to_string()))?;
    let config_dir = desktop_config_override();
    if let Some(path) = &config_dir {
        if !path.is_dir() {
            return Err(BootstrapError::Config(path.display().to_string()));
        }
    }
    let supervisor = Supervisor::start(crate::supervisor::RuntimePaths {
        resource_dir,
        data_dir,
        config_dir,
    })?;
    Ok(StartedRuntime {
        handle: RuntimeHandle::Local(supervisor),
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn accepts_remote_base_urls() {
        assert_eq!(
            normalize_remote_url("http://192.168.1.4:18081/").unwrap(),
            "http://192.168.1.4:18081"
        );
        assert_eq!(
            normalize_remote_url("https://node.example.com/tq").unwrap(),
            "https://node.example.com/tq"
        );
    }

    #[test]
    fn rejects_unsafe_remote_urls() {
        assert!(normalize_remote_url("file:///etc/passwd").is_err());
        assert!(normalize_remote_url("http://user:pass@host:1").is_err());
        assert!(normalize_remote_url("http://host:1/?token=x").is_err());
        assert!(normalize_remote_url("http://").is_err());
    }

    #[test]
    fn local_mode_does_not_enable_remote() {
        let dir = std::env::temp_dir().join(format!(
            "tqsdk-connection-test-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        fs::write(
            dir.join("connection.json"),
            r#"{"mode":"local","api_base":"http://127.0.0.1:1"}"#,
        )
        .unwrap();
        // A real TQSDK_NODE_URL in the developer environment must not make this
        // unit test flaky; the env branch is tested by the pure URL helpers.
        if std::env::var_os("TQSDK_NODE_URL").is_none() {
            assert!(load_remote_config(&dir).unwrap().is_none());
        }
        let _ = fs::remove_dir_all(&dir);
    }
}
