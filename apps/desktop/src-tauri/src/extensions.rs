use serde::Serialize;
use std::path::{Path, PathBuf};
use tauri::{AppHandle, Manager};
use tqsdk_wasm_host::manifest::ExtensionInfo;
use tqsdk_wasm_host::registry::{validate_extension_dir, ExtensionRegistry};
use tqsdk_wasm_host::sandbox::{
    SandboxLimits, StrategyAction, WasmIndicatorHost, WasmStrategyHost,
};

fn extension_roots(app: &AppHandle) -> Result<Vec<PathBuf>, String> {
    let data = app
        .path()
        .app_data_dir()
        .map_err(|error| error.to_string())?
        .join("extensions");
    let resources = app
        .path()
        .resource_dir()
        .map_err(|error| error.to_string())?;
    let resources = if resources.join("resources").is_dir() {
        resources.join("resources").join("extensions")
    } else {
        resources.join("extensions")
    };
    Ok(vec![data, resources])
}

fn copy_dir(source: &Path, target: &Path) -> std::io::Result<()> {
    std::fs::create_dir_all(target)?;
    for entry in std::fs::read_dir(source)? {
        let entry = entry?;
        let path = entry.path();
        let next = target.join(entry.file_name());
        if path.is_dir() {
            copy_dir(&path, &next)?;
        } else {
            std::fs::copy(&path, &next)?;
        }
    }
    Ok(())
}

pub fn list(app: &AppHandle) -> Result<Vec<ExtensionInfo>, String> {
    let registry = ExtensionRegistry::new(extension_roots(app)?);
    registry.list().map_err(|error| error.to_string())
}

pub fn validate(path: &Path) -> Result<tqsdk_wasm_host::registry::ValidationReport, String> {
    validate_extension_dir(path).map_err(|error| error.to_string())
}

pub fn install(app: &AppHandle, source: &Path) -> Result<ExtensionInfo, String> {
    if !source.is_dir() {
        return Err(format!("not a directory: {}", source.display()));
    }
    let report = validate(source)?;
    let target_root = app
        .path()
        .app_data_dir()
        .map_err(|error| error.to_string())?
        .join("extensions");
    std::fs::create_dir_all(&target_root).map_err(|error| error.to_string())?;
    let target = target_root.join(format!(
        "{}@{}",
        report.extension.id, report.extension.version
    ));
    if target.exists() {
        return Err(format!("extension already installed: {}", target.display()));
    }
    let staging = target.with_extension("installing");
    let _ = std::fs::remove_dir_all(&staging);
    copy_dir(source, &staging).map_err(|error| error.to_string())?;
    std::fs::rename(&staging, &target).map_err(|error| error.to_string())?;
    // Re-read the installed copy, not the source, so the returned hash/path
    // describe exactly what was registered.
    let info =
        tqsdk_wasm_host::manifest::read_manifest(&target).map_err(|error| error.to_string())?;
    Ok(info)
}

#[derive(Debug, Serialize)]
pub struct ComputeReport {
    pub extension: String,
    pub outputs: Vec<Vec<f64>>,
}

pub fn compute_indicator(
    app: &AppHandle,
    id: &str,
    bars: Vec<Vec<f64>>,
    params: Vec<f64>,
    output_count: usize,
) -> Result<ComputeReport, String> {
    let registry = ExtensionRegistry::new(extension_roots(app)?);
    let extension = registry
        .find(id)
        .map_err(|error| error.to_string())?
        .ok_or_else(|| format!("extension not found: {id}"))?;
    if extension.kind != "indicator" {
        return Err(format!("{} is not an indicator", extension.id));
    }
    let mut fixed = Vec::with_capacity(bars.len());
    for row in bars {
        if row.len() < 5 {
            return Err("every bar must contain open/high/low/close/volume".into());
        }
        fixed.push([row[0], row[1], row[2], row[3], row[4]]);
    }
    let host = WasmIndicatorHost::load(&extension.wasm_path, SandboxLimits::default())
        .map_err(|error| error.to_string())?;
    let outputs = host
        .compute(&fixed, &params, output_count)
        .map_err(|error| error.to_string())?;
    Ok(ComputeReport {
        extension: extension.id,
        outputs,
    })
}

pub fn run_strategy(
    app: &AppHandle,
    id: &str,
    event_kind: u32,
    payload: &[u8],
    output_capacity: usize,
) -> Result<Vec<StrategyAction>, String> {
    let registry = ExtensionRegistry::new(extension_roots(app)?);
    let extension = registry
        .find(id)
        .map_err(|error| error.to_string())?
        .ok_or_else(|| format!("extension not found: {id}"))?;
    if extension.kind != "strategy" {
        return Err(format!("{} is not a strategy", extension.id));
    }
    let host = WasmStrategyHost::load(&extension.wasm_path, SandboxLimits::default())
        .map_err(|error| error.to_string())?;
    host.run_event(event_kind, payload, output_capacity)
        .map_err(|error| error.to_string())
}
