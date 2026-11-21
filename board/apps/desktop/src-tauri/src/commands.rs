use crate::bootstrap::{start_runtime, BootstrapResponse};
use crate::extensions::{self, ComputeReport};
use crate::state::DesktopState;
use crate::supervisor::RuntimeStatus;
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::io::Read;
use tauri::{AppHandle, Manager, State};
use tqsdk_wasm_host::manifest::ExtensionInfo;
use tqsdk_wasm_host::registry::ValidationReport;

const MAX_REQUEST_BODY: usize = 8 * 1024 * 1024;
const MAX_RESPONSE_BODY: u64 = 32 * 1024 * 1024;

#[tauri::command]
pub fn bootstrap_runtime(
    app: AppHandle,
    state: State<'_, DesktopState>,
) -> Result<BootstrapResponse, String> {
    if let Some(current) = state.current()? {
        return Ok(current);
    }
    let mut started = start_runtime(&app).map_err(|error| error.to_string())?;
    let response = started.response();
    let _ = state.register_allowed_endpoint(&response.api_base);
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
    let mut started = start_runtime(&app).map_err(|error| error.to_string())?;
    let response = started.response();
    let _ = state.register_allowed_endpoint(&response.api_base);
    state.store(started)?;
    Ok(response)
}

/// Register the active node origin so the REST bridge can reach a remote node.
/// Loopback is always allowed; arbitrary internet origins are not.
#[tauri::command]
pub fn desktop_register_endpoint(
    state: State<'_, DesktopState>,
    url: String,
) -> Result<(), String> {
    state.register_allowed_endpoint(&url)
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

#[derive(Debug, Serialize)]
pub struct DesktopProbeResponse {
    pub status: u16,
}

fn http_agent(timeout_secs: u64) -> ureq::Agent {
    ureq::AgentBuilder::new()
        .timeout_connect(std::time::Duration::from_secs(3))
        .timeout(std::time::Duration::from_secs(timeout_secs))
        // Do not follow redirects: a registered node origin must not pivot the
        // bridge to a different host.
        .redirects(0)
        .build()
}

fn read_response_body(response: ureq::Response) -> Result<String, String> {
    let mut body = String::new();
    response
        .into_reader()
        .take(MAX_RESPONSE_BODY + 1)
        .read_to_string(&mut body)
        .map_err(|error| error.to_string())?;
    if body.len() as u64 > MAX_RESPONSE_BODY {
        return Err("desktop_http response body is too large".into());
    }
    Ok(body)
}

/// REST bridge for the WebView. WebKitGTK blocks cross-origin HTTP requests
/// from the dev URL to the sidecar port in some desktop builds; routing REST
/// through the native process keeps the API same-origin while the high-frequency
/// WebSocket remains a direct connection to the selected node.
#[tauri::command]
pub fn desktop_http(
    state: State<'_, DesktopState>,
    request: DesktopHttpRequest,
) -> Result<DesktopHttpResponse, String> {
    if !state.endpoint_allowed(&request.url) {
        return Err("desktop_http URL is not the registered node endpoint".into());
    }
    if request.body.as_deref().map_or(0, str::len) > MAX_REQUEST_BODY {
        return Err("desktop_http request body is too large".into());
    }
    let agent = http_agent(15);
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
    let body = read_response_body(response)?;
    Ok(DesktopHttpResponse {
        status,
        headers,
        body,
    })
}

#[tauri::command]
pub fn desktop_probe_endpoint(url: String, token: String) -> Result<DesktopProbeResponse, String> {
    let value = url.trim().trim_end_matches('/');
    if !(value.starts_with("http://") || value.starts_with("https://"))
        || value.contains('@')
        || value.chars().any(char::is_whitespace)
    {
        return Err("invalid http(s) endpoint".into());
    }
    let health = format!("{value}/healthz");
    let mut call = http_agent(5).request("GET", &health);
    if !token.trim().is_empty() {
        call = call.set("Authorization", &format!("Bearer {}", token.trim()));
    }
    let response = match call.call() {
        Ok(response) => response,
        Err(ureq::Error::Status(_, response)) => response,
        Err(error) => return Err(error.to_string()),
    };
    Ok(DesktopProbeResponse {
        status: response.status(),
    })
}


/// Persist the endpoint used by the next desktop launch. This lets a board-only
/// workstation start without local sidecars: `start_runtime` reads this file
/// before looking for gw/node binaries.
#[tauri::command]
pub fn desktop_save_connection(
    app: AppHandle,
    state: State<'_, DesktopState>,
    mode: String,
    api_base: Option<String>,
    token: Option<String>,
) -> Result<(), String> {
    let data_dir = app
        .path()
        .app_data_dir()
        .map_err(|error| error.to_string())?;
    std::fs::create_dir_all(&data_dir).map_err(|error| error.to_string())?;
    let path = data_dir.join("connection.json");
    if mode == "local" {
        match std::fs::remove_file(&path) {
            Ok(()) => {}
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
            Err(error) => return Err(error.to_string()),
        }
        return Ok(());
    }
    if mode != "remote" {
        return Err("connection mode must be local or remote".into());
    }
    let base = api_base.unwrap_or_default();
    let origin = crate::state::endpoint_origin(&base)
        .ok_or_else(|| "invalid http(s) node endpoint".to_string())?;
    let payload = serde_json::json!({
        "mode": "remote",
        "api_base": base.trim().trim_end_matches('/'),
        "token": token.unwrap_or_default().trim(),
    });
    let staging = path.with_extension("json.tmp");
    {
        let mut options = std::fs::OpenOptions::new();
        options.create(true).truncate(true).write(true);
        #[cfg(unix)]
        {
            use std::os::unix::fs::OpenOptionsExt;
            options.mode(0o600);
        }
        let mut file = options.open(&staging).map_err(|error| error.to_string())?;
        use std::io::Write;
        file.write_all(serde_json::to_string_pretty(&payload).unwrap_or_default().as_bytes())
            .map_err(|error| error.to_string())?;
    }
    std::fs::rename(&staging, &path).map_err(|error| error.to_string())?;
    state.register_allowed_endpoint(&origin)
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
