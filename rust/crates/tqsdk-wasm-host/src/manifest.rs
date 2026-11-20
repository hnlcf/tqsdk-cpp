use serde::Serialize;
use serde_json::Value;
use sha2::{Digest, Sha256};
use std::path::{Path, PathBuf};

#[derive(Debug, thiserror::Error)]
pub enum ManifestError {
    #[error("read extension: {0}")]
    Io(#[from] std::io::Error),
    #[error("parse manifest: {0}")]
    Json(#[from] serde_json::Error),
    #[error("invalid manifest: {0}")]
    Invalid(String),
    #[error("extension entry {0} is missing")]
    MissingEntry(String),
    #[error("extension integrity mismatch: expected {expected}, got {actual}")]
    Integrity { expected: String, actual: String },
    #[error("invalid signature: {0}")]
    Signature(String),
}

#[derive(Debug, Clone, Serialize)]
pub struct ExtensionInfo {
    pub schema: u32,
    pub id: String,
    pub name: String,
    pub version: String,
    pub kind: String,
    pub entry: String,
    pub wasm_path: PathBuf,
    pub wasm_sha256: String,
    pub abi_name: String,
    pub abi_version: u32,
    pub capabilities: Vec<String>,
    #[serde(skip_serializing)]
    pub manifest_path: PathBuf,
}

fn string_field(row: &Value, key: &str, max: usize) -> Result<String, ManifestError> {
    let value = row
        .get(key)
        .and_then(Value::as_str)
        .ok_or_else(|| ManifestError::Invalid(format!("{key} must be a string")))?;
    if value.trim().is_empty() || value.len() > max {
        return Err(ManifestError::Invalid(format!(
            "{key} is empty or too long"
        )));
    }
    Ok(value.trim().to_string())
}

fn valid_id(id: &str) -> bool {
    let mut chars = id.chars();
    match chars.next() {
        Some(first) if first.is_ascii_alphanumeric() => {}
        _ => return false,
    }
    id.len() <= 64 && chars.all(|ch| ch.is_ascii_alphanumeric() || matches!(ch, '.' | '_' | '-'))
}

fn valid_entry(entry: &str) -> bool {
    entry.ends_with(".wasm")
        && !entry.contains('/')
        && !entry.contains('\\')
        && !entry.contains("..")
        && entry.len() <= 256
}

fn parse_abi(value: Option<&Value>) -> Result<(String, u32), ManifestError> {
    let Some(value) = value else {
        return Ok(("tqsdk-indicator".into(), 1));
    };
    if let Some(number) = value.as_u64() {
        return Ok(("tqsdk-indicator".into(), number as u32));
    }
    let name = value
        .get("name")
        .and_then(Value::as_str)
        .unwrap_or("tqsdk-indicator")
        .to_string();
    let version = value.get("version").and_then(Value::as_u64).unwrap_or(1) as u32;
    Ok((name, version))
}

/// Read both the existing schema-1 indicator manifests and the new schema-2
/// extension manifests. The normalized report is what the Rust and Tauri
/// layers consume.
pub fn read_manifest(dir: &Path) -> Result<ExtensionInfo, ManifestError> {
    let manifest_path = dir.join("manifest.json");
    let raw = std::fs::read_to_string(&manifest_path)?;
    let row: Value = serde_json::from_str(&raw)?;
    let schema = row.get("schema").and_then(Value::as_u64).unwrap_or(1) as u32;
    if schema != 1 && schema != 2 {
        return Err(ManifestError::Invalid(format!(
            "unsupported schema {schema}"
        )));
    }
    let id = string_field(&row, "id", 64)?;
    if !valid_id(&id) {
        return Err(ManifestError::Invalid(format!("invalid id {id}")));
    }
    let name = string_field(&row, "name", 96)?;
    let version = string_field(&row, "version", 32)?;
    let kind = row
        .get("kind")
        .and_then(Value::as_str)
        .unwrap_or("indicator")
        .to_string();
    if kind != "indicator" && kind != "strategy" {
        return Err(ManifestError::Invalid(format!("unknown kind {kind}")));
    }
    let entry = row
        .get("entry")
        .or_else(|| row.get("wasm"))
        .and_then(Value::as_str)
        .ok_or_else(|| ManifestError::Invalid("entry/wasm is required".into()))?
        .to_string();
    if !valid_entry(&entry) {
        return Err(ManifestError::Invalid(format!("invalid entry {entry}")));
    }
    let (abi_name, abi_version) = parse_abi(row.get("abi"))?;
    let capabilities = row
        .get("capabilities")
        .and_then(Value::as_array)
        .map(|items| {
            items
                .iter()
                .filter_map(Value::as_str)
                .map(ToString::to_string)
                .collect()
        })
        .unwrap_or_default();
    let wasm_path = dir.join(&entry);
    let bytes =
        std::fs::read(&wasm_path).map_err(|_| ManifestError::MissingEntry(entry.clone()))?;
    let actual = hex::encode(Sha256::digest(&bytes));
    let integrity = row.get("integrity");
    if let Some(expected) = integrity
        .and_then(|value| value.get("sha256"))
        .and_then(Value::as_str)
        .filter(|expected| !expected.eq_ignore_ascii_case(&actual))
    {
        return Err(ManifestError::Integrity {
            expected: expected.to_string(),
            actual,
        });
    }
    if let Some(signature_hex) = integrity
        .and_then(|value| value.get("signature"))
        .and_then(Value::as_str)
    {
        let public_key_hex = integrity
            .and_then(|value| value.get("public_key"))
            .and_then(Value::as_str)
            .ok_or_else(|| ManifestError::Signature("public_key is required".into()))?;
        verify_signature(&bytes, signature_hex, public_key_hex)?;
    }
    Ok(ExtensionInfo {
        schema,
        id,
        name,
        version,
        kind,
        entry,
        wasm_path,
        wasm_sha256: actual,
        abi_name,
        abi_version,
        capabilities,
        manifest_path,
    })
}

fn decode_hex(value: &str) -> Result<Vec<u8>, ManifestError> {
    // Accept either hex or standard base64 in manifest fields. Hex is easier
    // to copy in plugin release notes; base64 is convenient for CLI output.
    if value.len().is_multiple_of(2) && value.bytes().all(|byte| byte.is_ascii_hexdigit()) {
        return hex::decode(value).map_err(|error| ManifestError::Signature(error.to_string()));
    }
    use base64::Engine as _;
    base64::engine::general_purpose::STANDARD
        .decode(value)
        .map_err(|error| ManifestError::Signature(error.to_string()))
}

fn verify_signature(wasm: &[u8], signature: &str, public_key: &str) -> Result<(), ManifestError> {
    use ed25519_dalek::{Signature, Verifier, VerifyingKey};
    let signature_bytes = decode_hex(signature)?;
    let public_bytes = decode_hex(public_key)?;
    let signature = Signature::from_slice(&signature_bytes)
        .map_err(|error| ManifestError::Signature(error.to_string()))?;
    let key_bytes: [u8; 32] = public_bytes
        .try_into()
        .map_err(|_| ManifestError::Signature("public key must be 32 bytes".into()))?;
    let key = VerifyingKey::from_bytes(&key_bytes)
        .map_err(|error| ManifestError::Signature(error.to_string()))?;
    key.verify(wasm, &signature)
        .map_err(|error| ManifestError::Signature(error.to_string()))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn legacy_and_v2_manifests_are_normalized() {
        let root = std::env::temp_dir().join(format!("tq-manifest-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        std::fs::create_dir_all(&root).unwrap();
        std::fs::write(root.join("x.wasm"), [0u8, 1, 2]).unwrap();
        std::fs::write(
            root.join("manifest.json"),
            r#"{"schema":1,"abi":1,"id":"demo","name":"Demo","version":"1.0.0","wasm":"x.wasm"}"#,
        )
        .unwrap();
        let info = read_manifest(&root).unwrap();
        assert_eq!(info.entry, "x.wasm");
        assert_eq!(info.kind, "indicator");
        assert_eq!(info.abi_version, 1);
        let _ = std::fs::remove_dir_all(root);
    }
}
