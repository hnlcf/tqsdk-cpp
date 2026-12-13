//! Phase 0 contract inventory and golden corpus support.
//!
//! This crate is intentionally a test/tooling adapter. `serde_json::Value` is
//! used for intentionally open wire payloads and for the inventory files; it is
//! not a precedent for the future Rust node core, which must use typed structs
//! and enums for domain data.

use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value, json};
use std::collections::{BTreeMap, BTreeSet};
use std::fmt;
use std::fs;
use std::path::{Path, PathBuf};

pub const CONTRACT_SCHEMA_VERSION: u32 = 1;
pub const GOLDEN_SCHEMA_VERSION: u32 = 1;

#[derive(Debug)]
pub enum ContractError {
    Io { path: PathBuf, message: String },
    Json { path: PathBuf, message: String },
    Manifest(String),
    Record(String),
}

impl fmt::Display for ContractError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            ContractError::Io { path, message } => {
                write!(f, "io error at {}: {message}", path.display())
            }
            ContractError::Json { path, message } => {
                write!(f, "json error at {}: {message}", path.display())
            }
            ContractError::Manifest(message) => write!(f, "manifest error: {message}"),
            ContractError::Record(message) => write!(f, "golden record error: {message}"),
        }
    }
}

impl std::error::Error for ContractError {}

fn io_error(path: &Path, error: std::io::Error) -> ContractError {
    ContractError::Io {
        path: path.to_path_buf(),
        message: error.to_string(),
    }
}

fn json_error(path: &Path, error: serde_json::Error) -> ContractError {
    ContractError::Json {
        path: path.to_path_buf(),
        message: error.to_string(),
    }
}

fn read_to_string(path: &Path) -> Result<String, ContractError> {
    fs::read_to_string(path).map_err(|error| io_error(path, error))
}

fn read_json<T: DeserializeOwned>(path: &Path) -> Result<T, ContractError> {
    let text = read_to_string(path)?;
    serde_json::from_str(&text).map_err(|error| json_error(path, error))
}

fn read_json_value(path: &Path) -> Result<Value, ContractError> {
    read_json(path)
}

#[derive(Debug, Clone, Default, Deserialize, Serialize)]
pub struct Baseline {
    #[serde(default)]
    pub git_commit: String,
    #[serde(default)]
    pub version: String,
    #[serde(default)]
    pub git_tag: String,
    #[serde(default)]
    pub product_version: String,
    #[serde(default)]
    pub frozen_at: String,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
pub struct Surface {
    pub id: String,
    pub path: String,
    #[serde(default)]
    pub count: usize,
    #[serde(default)]
    pub source_of_truth: Vec<String>,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
pub struct InventoryManifest {
    pub schema_version: u32,
    #[serde(default)]
    pub contract_set: String,
    #[serde(default)]
    pub phase: String,
    #[serde(default)]
    pub status: String,
    #[serde(default)]
    pub baseline: Baseline,
    #[serde(default)]
    pub surfaces: Vec<Surface>,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
pub struct GoldenCase {
    pub id: String,
    pub file: String,
    #[serde(default)]
    pub kind: String,
    #[serde(default)]
    pub key: String,
    #[serde(default)]
    pub category: String,
    #[serde(default)]
    pub records: usize,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
pub struct GoldenManifest {
    pub schema_version: u32,
    #[serde(default)]
    pub corpus: String,
    #[serde(default)]
    pub phase: String,
    #[serde(default)]
    pub generated_by: String,
    #[serde(default)]
    pub baseline: Baseline,
    #[serde(default)]
    pub cases: Vec<GoldenCase>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Deserialize, Serialize)]
#[serde(rename_all = "lowercase")]
pub enum CompareMode {
    #[default]
    Exact,
    Shape,
    Advisory,
}

#[derive(Debug, Deserialize)]
struct RawCase {
    case_id: String,
    #[serde(default)]
    compare: CompareMode,
    #[serde(default)]
    volatile_paths: Vec<String>,
    #[serde(flatten)]
    fields: Map<String, Value>,
}

#[derive(Debug, Clone)]
pub struct CaseRecord {
    pub case_id: String,
    pub compare: CompareMode,
    pub volatile_paths: Vec<String>,
    pub fields: Map<String, Value>,
    pub file: String,
}

impl CaseRecord {
    /// Payload after volatile fields are masked. `compare` and
    /// `volatile_paths` are harness metadata and are not part of the payload.
    pub fn normalized_payload(&self) -> Value {
        let mut value = Value::Object(self.fields.clone());
        mask_volatile(&mut value, &self.volatile_paths);
        value
    }

    pub fn kind(&self) -> &str {
        self.fields
            .get("kind")
            .and_then(Value::as_str)
            .unwrap_or("unknown")
    }
}

#[derive(Debug, Clone)]
pub struct Corpus {
    pub root: PathBuf,
    pub manifest: GoldenManifest,
    pub records: Vec<CaseRecord>,
}

impl Corpus {
    pub fn load(root: impl AsRef<Path>) -> Result<Self, ContractError> {
        let root = root.as_ref().to_path_buf();
        let manifest_path = root.join("manifest.json");
        let manifest: GoldenManifest = read_json(&manifest_path)?;
        if manifest.schema_version != GOLDEN_SCHEMA_VERSION {
            return Err(ContractError::Manifest(format!(
                "unsupported golden schema_version {} in {}",
                manifest.schema_version,
                manifest_path.display()
            )));
        }

        let mut records = Vec::new();
        let mut seen = BTreeSet::new();
        for case in &manifest.cases {
            let path = root.join(&case.file);
            let text = read_to_string(&path)?;
            let mut in_file = 0usize;
            for (line_index, line) in text.lines().enumerate() {
                if line.trim().is_empty() {
                    continue;
                }
                let raw: RawCase =
                    serde_json::from_str(line).map_err(|error| ContractError::Json {
                        path: path.clone(),
                        message: format!("line {}: {error}", line_index + 1),
                    })?;
                if !seen.insert(raw.case_id.clone()) {
                    return Err(ContractError::Record(format!(
                        "duplicate case_id '{}' in {}",
                        raw.case_id,
                        path.display()
                    )));
                }
                in_file += 1;
                records.push(CaseRecord {
                    case_id: raw.case_id,
                    compare: raw.compare,
                    volatile_paths: raw.volatile_paths,
                    fields: raw.fields,
                    file: case.file.clone(),
                });
            }
            if case.records != in_file {
                return Err(ContractError::Manifest(format!(
                    "case '{}' declares {} records but {} has {}",
                    case.id,
                    case.records,
                    path.display(),
                    in_file
                )));
            }
        }
        Ok(Self {
            root,
            manifest,
            records,
        })
    }

    pub fn record(&self, case_id: &str) -> Option<&CaseRecord> {
        self.records.iter().find(|record| record.case_id == case_id)
    }

    pub fn self_diff(&self) -> DiffReport {
        diff_corpora(self, self)
    }
}

#[derive(Debug, Clone)]
pub struct Inventory {
    pub root: PathBuf,
    pub manifest: InventoryManifest,
    surfaces: BTreeMap<String, Value>,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
pub struct RestRoute {
    pub id: String,
    pub method: String,
    pub path: String,
    #[serde(default)]
    pub handler: String,
    #[serde(default)]
    pub request: Value,
    #[serde(default)]
    pub response: Value,
    #[serde(default)]
    pub golden_cases: Vec<String>,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
pub struct RestInventory {
    #[serde(default)]
    pub schema_version: u32,
    #[serde(default)]
    pub routes: Vec<RestRoute>,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
pub struct IpcFrameType {
    pub code: u16,
    pub name: String,
    pub body: String,
    #[serde(default)]
    pub reserved: bool,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
pub struct IpcInventory {
    #[serde(default)]
    pub schema_version: u32,
    #[serde(default)]
    pub frame_types: Vec<IpcFrameType>,
    #[serde(default)]
    pub bodies: Vec<Value>,
    #[serde(default)]
    pub services: Vec<Value>,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
pub struct WsMessageDef {
    pub name: String,
    #[serde(default)]
    pub type_struct: String,
    #[serde(default)]
    pub discriminator: Value,
    #[serde(default)]
    pub fields: Vec<Value>,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
pub struct WsInventory {
    #[serde(default)]
    pub schema_version: u32,
    #[serde(default)]
    pub client_messages: Vec<WsMessageDef>,
    #[serde(default)]
    pub server_messages: Vec<WsMessageDef>,
    #[serde(default)]
    pub parse_errors: Vec<Value>,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
pub struct ConfigInventory {
    #[serde(default)]
    pub schema_version: u32,
    #[serde(default)]
    pub groups: Vec<Value>,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
pub struct DbInventory {
    #[serde(default)]
    pub schema_version: u32,
    #[serde(default)]
    pub databases: Vec<Value>,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
pub struct SerializationInventory {
    #[serde(default)]
    pub schema_version: u32,
    #[serde(default)]
    pub numeric: Value,
    #[serde(default)]
    pub enums: Value,
}

impl Inventory {
    pub fn load(root: impl AsRef<Path>) -> Result<Self, ContractError> {
        let root = root.as_ref().to_path_buf();
        let manifest_path = root.join("manifest.json");
        let manifest: InventoryManifest = read_json(&manifest_path)?;
        if manifest.schema_version != CONTRACT_SCHEMA_VERSION {
            return Err(ContractError::Manifest(format!(
                "unsupported inventory schema_version {} in {}",
                manifest.schema_version,
                manifest_path.display()
            )));
        }
        let mut surfaces = BTreeMap::new();
        for surface in &manifest.surfaces {
            let path = root.join(&surface.path);
            let value = read_json_value(&path)?;
            surfaces.insert(surface.id.clone(), value);
        }
        Ok(Self {
            root,
            manifest,
            surfaces,
        })
    }

    pub fn surface(&self, id: &str) -> Option<&Value> {
        self.surfaces.get(id)
    }

    fn parse_surface<T: DeserializeOwned>(&self, id: &str) -> Result<T, ContractError> {
        let value = self.surface(id).ok_or_else(|| {
            ContractError::Manifest(format!("inventory surface '{id}' is not loaded"))
        })?;
        serde_json::from_value(value.clone()).map_err(|error| {
            ContractError::Manifest(format!("inventory surface '{id}' failed to parse: {error}"))
        })
    }

    pub fn rest_node(&self) -> Result<RestInventory, ContractError> {
        self.parse_surface("rest.node")
    }

    pub fn rest_archive(&self) -> Result<RestInventory, ContractError> {
        self.parse_surface("rest.archive")
    }

    pub fn ipc(&self) -> Result<IpcInventory, ContractError> {
        self.parse_surface("ipc")
    }

    pub fn ws(&self) -> Result<WsInventory, ContractError> {
        self.parse_surface("ws")
    }

    pub fn config(&self) -> Result<ConfigInventory, ContractError> {
        self.parse_surface("config")
    }

    pub fn db(&self) -> Result<DbInventory, ContractError> {
        self.parse_surface("db")
    }

    pub fn serialization(&self) -> Result<SerializationInventory, ContractError> {
        self.parse_surface("serialization")
    }

    pub fn validate(&self) -> Result<(), ContractError> {
        for surface in &self.manifest.surfaces {
            let actual = match surface.id.as_str() {
                "ipc" => self.ipc()?.frame_types.len(),
                "rest.node" => self.rest_node()?.routes.len(),
                "rest.archive" => self.rest_archive()?.routes.len(),
                "ws" => {
                    let ws = self.ws()?;
                    ws.client_messages.len() + ws.server_messages.len()
                }
                "config" => self.config()?.groups.len(),
                "db" => self.db()?.databases.len(),
                "serialization" => 1,
                _ => continue,
            };
            if actual != surface.count {
                return Err(ContractError::Manifest(format!(
                    "surface '{}' declares {} items but inventory has {}",
                    surface.id, surface.count, actual
                )));
            }
        }
        Ok(())
    }
}

/// Recursively replace a field name anywhere in the tree.
pub fn mask_key_recursive(value: &mut Value, key: &str, replacement: &Value) {
    fn walk(value: &mut Value, key: &str, replacement: &Value, depth: usize) {
        if depth > 64 {
            return;
        }
        match value {
            Value::Object(map) => {
                for (name, child) in map.iter_mut() {
                    if name == key {
                        *child = replacement.clone();
                    } else {
                        walk(child, key, replacement, depth + 1);
                    }
                }
            }
            Value::Array(items) => {
                for item in items {
                    walk(item, key, replacement, depth + 1);
                }
            }
            _ => {}
        }
    }
    walk(value, key, replacement, 0);
}

fn set_dotted(value: &mut Value, segments: &[&str], index: usize, replacement: &Value) -> bool {
    if index >= segments.len() {
        *value = replacement.clone();
        return true;
    }
    let Value::Object(map) = value else {
        return false;
    };
    let Some(child) = map.get_mut(segments[index]) else {
        return false;
    };
    if index + 1 == segments.len() {
        *child = replacement.clone();
        true
    } else {
        set_dotted(child, segments, index + 1, replacement)
    }
}

/// Replace dotted paths such as `process.pid` with `"<volatile>"`. If a path
/// is not found at its dotted location, fall back to masking that field name
/// recursively (needed for nested WS message arrays).
pub fn mask_volatile(value: &mut Value, paths: &[String]) {
    let replacement = Value::String("<volatile>".to_string());
    for path in paths {
        let segments: Vec<&str> = path
            .split('.')
            .filter(|segment| !segment.is_empty())
            .collect();
        if segments.is_empty() {
            continue;
        }
        if !set_dotted(value, &segments, 0, &replacement)
            && let Some(last) = segments.last()
        {
            mask_key_recursive(value, last, &replacement);
        }
    }
}

/// Stable shape projection matching the C++ capture tool.
pub fn shape_of(value: &Value) -> Value {
    match value {
        Value::Null => json!("null"),
        Value::Bool(_) => json!("boolean"),
        Value::Number(_) => json!("number"),
        Value::String(_) => json!("string"),
        Value::Array(items) => {
            let shapes: Vec<Value> = items.iter().map(shape_of).collect();
            json!({
                "$type": "array",
                "len": items.len(),
                "items": shapes,
            })
        }
        Value::Object(map) => {
            let mut out = Map::new();
            for (key, child) in map {
                out.insert(key.clone(), shape_of(child));
            }
            Value::Object(out)
        }
    }
}

#[derive(Debug, Clone, Serialize)]
pub struct Difference {
    pub path: String,
    pub kind: String,
    pub baseline: Option<Value>,
    pub candidate: Option<Value>,
}

#[derive(Debug, Clone, Default, Serialize)]
pub struct DiffReport {
    pub compared: usize,
    pub hard: Vec<Difference>,
    pub advisory: Vec<Difference>,
    pub missing: Vec<String>,
    pub extra: Vec<String>,
}

impl DiffReport {
    pub fn is_clean(&self) -> bool {
        self.hard.is_empty() && self.missing.is_empty() && self.extra.is_empty()
    }

    pub fn summary(&self) -> String {
        if self.is_clean() {
            format!(
                "OK: {} cases compared, no hard differences ({} advisory)",
                self.compared,
                self.advisory.len()
            )
        } else {
            format!(
                "FAIL: compared={} hard={} missing={} extra={} advisory={}",
                self.compared,
                self.hard.len(),
                self.missing.len(),
                self.extra.len(),
                self.advisory.len()
            )
        }
    }
}

fn join_path(parent: &str, key: &str) -> String {
    if parent.is_empty() {
        key.to_string()
    } else {
        format!("{parent}.{key}")
    }
}

fn diff_value(
    path: &str,
    baseline: &Value,
    candidate: &Value,
    out: &mut Vec<Difference>,
    limit: usize,
) {
    if baseline == candidate || out.len() >= limit {
        return;
    }
    match (baseline, candidate) {
        (Value::Object(left), Value::Object(right)) => {
            let mut keys: BTreeSet<&str> = BTreeSet::new();
            keys.extend(left.keys().map(String::as_str));
            keys.extend(right.keys().map(String::as_str));
            for key in keys {
                if out.len() >= limit {
                    return;
                }
                let child_path = join_path(path, key);
                match (left.get(key), right.get(key)) {
                    (Some(a), Some(b)) => diff_value(&child_path, a, b, out, limit),
                    (Some(a), None) => out.push(Difference {
                        path: child_path,
                        kind: "missing".to_string(),
                        baseline: Some(a.clone()),
                        candidate: None,
                    }),
                    (None, Some(b)) => out.push(Difference {
                        path: child_path,
                        kind: "extra".to_string(),
                        baseline: None,
                        candidate: Some(b.clone()),
                    }),
                    (None, None) => {}
                }
            }
        }
        (Value::Array(left), Value::Array(right)) => {
            if left.len() != right.len() {
                out.push(Difference {
                    path: path.to_string(),
                    kind: "array_len".to_string(),
                    baseline: Some(json!(left.len())),
                    candidate: Some(json!(right.len())),
                });
            }
            for (index, (a, b)) in left.iter().zip(right.iter()).enumerate() {
                if out.len() >= limit {
                    return;
                }
                diff_value(&format!("{path}[{index}]"), a, b, out, limit);
            }
        }
        _ => out.push(Difference {
            path: path.to_string(),
            kind: if std::mem::discriminant(baseline) == std::mem::discriminant(candidate) {
                "value".to_string()
            } else {
                "type".to_string()
            },
            baseline: Some(baseline.clone()),
            candidate: Some(candidate.clone()),
        }),
    }
}

/// Compare two corpora. Records are matched by `case_id`; payloads are
/// compared after volatile masking. `compare=shape` means the capture tool
/// already stored a shape projection; the stored payload is compared exactly.
pub fn diff_corpora(baseline: &Corpus, candidate: &Corpus) -> DiffReport {
    let mut report = DiffReport::default();
    let baseline_by_id: BTreeMap<&str, &CaseRecord> = baseline
        .records
        .iter()
        .map(|record| (record.case_id.as_str(), record))
        .collect();
    let candidate_by_id: BTreeMap<&str, &CaseRecord> = candidate
        .records
        .iter()
        .map(|record| (record.case_id.as_str(), record))
        .collect();

    for case_id in baseline_by_id.keys() {
        if !candidate_by_id.contains_key(case_id) {
            report.missing.push((*case_id).to_string());
        }
    }
    for case_id in candidate_by_id.keys() {
        if !baseline_by_id.contains_key(case_id) {
            report.extra.push((*case_id).to_string());
        }
    }

    for (case_id, base) in &baseline_by_id {
        let Some(cand) = candidate_by_id.get(case_id) else {
            continue;
        };
        report.compared += 1;
        if base.file != cand.file {
            report.hard.push(Difference {
                path: format!("{case_id}::file"),
                kind: "file".to_string(),
                baseline: Some(json!(base.file)),
                candidate: Some(json!(cand.file)),
            });
            continue;
        }
        if base.compare != cand.compare {
            report.hard.push(Difference {
                path: format!("{case_id}::compare"),
                kind: "compare_mode".to_string(),
                baseline: Some(json!(base.compare)),
                candidate: Some(json!(cand.compare)),
            });
            continue;
        }
        let mut differences = Vec::new();
        diff_value(
            case_id,
            &base.normalized_payload(),
            &cand.normalized_payload(),
            &mut differences,
            500,
        );
        if base.compare == CompareMode::Advisory {
            report.advisory.extend(differences);
        } else {
            report.hard.extend(differences);
        }
    }
    report
}
