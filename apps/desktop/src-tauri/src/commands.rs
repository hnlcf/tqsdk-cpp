use crate::bootstrap::{start_runtime, BootstrapResponse};
use crate::extensions::{self, ComputeReport};
use crate::state::DesktopState;
use crate::supervisor::RuntimeStatus;
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use tauri::{AppHandle, Manager, State};
use tqsdk_wasm_host::manifest::ExtensionInfo;
use tqsdk_wasm_host::registry::ValidationReport;

#[tauri::command]
pub fn bootstrap_runtime(
    app: AppHandle,
    state: State<'_, DesktopState>,
) -> Result<BootstrapResponse, String> {
    if let Some(current) = state.current()? {
        return Ok(current);
    }
    let started = start_runtime(&app).map_err(|error| error.to_string())?;
    let response = started.response.clone();
    state.store(started)?;
    Ok(response)
}

#[tauri::command]
pub fn runtime_status(state: State<'_, DesktopState>) -> Result<RuntimeStatus, String> {
    state.status()
}

#[tauri::command]
pub fn shutdown_runtime(state: State<'_, DesktopState>) -> Result<(), String> {
    state.shutdown();
    Ok(())
}

#[tauri::command]
pub fn restart_runtime(
    app: AppHandle,
    state: State<'_, DesktopState>,
) -> Result<BootstrapResponse, String> {
    state.shutdown();
    let started = start_runtime(&app).map_err(|error| error.to_string())?;
    let response = started.response.clone();
    state.store(started)?;
    Ok(response)
}

#[derive(Debug, Deserialize)]
pub struct DesktopHttpRequest {
    pub method: String,
    pub url: String,
    #[serde(default)]
    pub headers: HashMap<String, String>,
    #[serde(default)]
    pub body: Option<String>,
}

#[derive(Debug, Serialize)]
pub struct DesktopHttpResponse {
    pub status: u16,
    pub headers: HashMap<String, String>,
    pub body: String,
}

/// REST bridge for the WebView. WebKitGTK blocks cross-origin HTTP requests
/// from the dev URL to the loopback sidecar port in some desktop builds;
/// routing REST through the native process keeps the API same-origin while
/// the high-frequency WebSocket remains a direct loopback connection.
#[tauri::command]
pub fn desktop_http(request: DesktopHttpRequest) -> Result<DesktopHttpResponse, String> {
    if !(request.url.starts_with("http://127.0.0.1:")
        || request.url.starts_with("http://localhost:"))
    {
        return Err("desktop_http only permits loopback HTTP URLs".into());
    }
    if request.body.as_deref().map_or(0, str::len) > 8 * 1024 * 1024 {
        return Err("desktop_http request body is too large".into());
    }
    let agent = ureq::AgentBuilder::new()
        .timeout_connect(std::time::Duration::from_secs(3))
        .timeout(std::time::Duration::from_secs(15))
        .build();
    let mut call = agent.request(&request.method, &request.url);
    for (name, value) in &request.headers {
        call = call.set(name, value);
    }
    let result = if let Some(body) = request.body.as_deref() {
        call.send_string(body)
    } else {
        call.call()
    };
    let response = match result {
        Ok(response) => response,
        Err(ureq::Error::Status(_, response)) => response,
        Err(error) => return Err(error.to_string()),
    };
    let mut headers = HashMap::new();
    for name in response.headers_names() {
        if let Some(value) = response.header(&name) {
            headers.insert(name, value.to_string());
        }
    }
    let status = response.status();
    let body = response.into_string().map_err(|error| error.to_string())?;
    Ok(DesktopHttpResponse {
        status,
        headers,
        body,
    })
}

#[tauri::command]
pub fn desktop_diagnostic(app: AppHandle, message: String) {
    if let Ok(data_dir) = app.path().app_data_dir() {
        let _ = std::fs::create_dir_all(&data_dir);
        let _ = std::fs::OpenOptions::new()
            .create(true)
            .append(true)
            .open(data_dir.join("desktop-diagnostics.log"))
            .and_then(|mut file| {
                use std::io::Write;
                writeln!(file, "{message}")
            });
    }
}

#[tauri::command]
pub fn list_extensions(app: AppHandle) -> Result<Vec<ExtensionInfo>, String> {
    extensions::list(&app)
}

#[tauri::command]
pub fn validate_extension(path: String) -> Result<ValidationReport, String> {
    extensions::validate(std::path::Path::new(&path))
}

#[tauri::command]
pub fn install_extension(app: AppHandle, path: String) -> Result<ExtensionInfo, String> {
    extensions::install(&app, std::path::Path::new(&path))
}

#[tauri::command]
pub fn compute_indicator(
    app: AppHandle,
    id: String,
    bars: Vec<Vec<f64>>,
    params: Vec<f64>,
    output_count: usize,
) -> Result<ComputeReport, String> {
    extensions::compute_indicator(&app, &id, bars, params, output_count)
}

#[tauri::command]
pub fn run_strategy_event(
    app: AppHandle,
    id: String,
    event_kind: u32,
    payload: Vec<u8>,
    output_capacity: usize,
) -> Result<Vec<tqsdk_wasm_host::sandbox::StrategyAction>, String> {
    extensions::run_strategy(&app, &id, event_kind, &payload, output_capacity)
}
