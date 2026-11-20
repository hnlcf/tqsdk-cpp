use crate::supervisor::{RuntimeStatus, Supervisor, SupervisorError};
use serde::Serialize;
use std::path::PathBuf;
use tauri::{AppHandle, Manager};

#[derive(Debug, Clone, Serialize)]
pub struct BootstrapResponse {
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
    #[error(transparent)]
    Supervisor(#[from] SupervisorError),
}

pub struct StartedRuntime {
    pub supervisor: Supervisor,
    pub response: BootstrapResponse,
}

fn desktop_config_override() -> Option<PathBuf> {
    std::env::var_os("TQSDK_DESKTOP_CONFIG_DIR")
        .filter(|value| !value.is_empty())
        .map(PathBuf::from)
}

pub fn start_runtime(app: &AppHandle) -> Result<StartedRuntime, BootstrapError> {
    let resource_dir = app
        .path()
        .resource_dir()
        .map_err(|error| BootstrapError::Path(error.to_string()))?;
    let data_dir = app
        .path()
        .app_data_dir()
        .map_err(|error| BootstrapError::Path(error.to_string()))?;
    let config_dir = desktop_config_override();
    if let Some(path) = &config_dir {
        if !path.is_dir() {
            return Err(BootstrapError::Config(path.display().to_string()));
        }
    }
    let mut supervisor = Supervisor::start(crate::supervisor::RuntimePaths {
        resource_dir,
        data_dir,
        config_dir,
    })?;
    let response = BootstrapResponse {
        api_base: supervisor.api_base(),
        token: supervisor.token().to_string(),
        runtime: supervisor.status(),
    };
    Ok(StartedRuntime {
        supervisor,
        response,
    })
}
