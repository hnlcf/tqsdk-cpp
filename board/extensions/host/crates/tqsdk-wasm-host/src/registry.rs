use crate::manifest::{ExtensionInfo, ManifestError, read_manifest};
use serde::Serialize;
use std::path::{Path, PathBuf};

#[derive(Debug, thiserror::Error)]
pub enum RegistryError {
    #[error(transparent)]
    Manifest(#[from] ManifestError),
    #[error("read extension directory: {0}")]
    Io(#[from] std::io::Error),
}

#[derive(Debug, Default)]
pub struct ExtensionRegistry {
    roots: Vec<PathBuf>,
}

#[derive(Debug, Serialize)]
pub struct ValidationReport {
    pub extension: ExtensionInfo,
    pub imports_allowed: bool,
}

impl ExtensionRegistry {
    pub fn new(roots: impl IntoIterator<Item = PathBuf>) -> Self {
        Self {
            roots: roots.into_iter().collect(),
        }
    }

    pub fn list(&self) -> Result<Vec<ExtensionInfo>, RegistryError> {
        let mut found = Vec::new();
        for root in &self.roots {
            let entries = match std::fs::read_dir(root) {
                Ok(entries) => entries,
                Err(error) if error.kind() == std::io::ErrorKind::NotFound => continue,
                Err(error) => return Err(error.into()),
            };
            for entry in entries {
                let path = entry?.path();
                if !path.is_dir() {
                    continue;
                }
                if path.join("manifest.json").is_file() {
                    found.push(read_manifest(&path)?);
                }
            }
        }
        found.sort_by(|a, b| a.id.cmp(&b.id).then(a.version.cmp(&b.version)));
        Ok(found)
    }

    pub fn find(&self, id: &str) -> Result<Option<ExtensionInfo>, RegistryError> {
        Ok(self.list()?.into_iter().rev().find(|item| item.id == id))
    }
}

pub fn validate_extension_dir(dir: &Path) -> Result<ValidationReport, ManifestError> {
    let extension = read_manifest(dir)?;
    if extension.abi_name != "tqsdk-indicator" && extension.abi_name != "tqsdk-strategy" {
        return Err(ManifestError::Invalid(format!(
            "unsupported ABI {}",
            extension.abi_name
        )));
    }
    Ok(ValidationReport {
        extension,
        imports_allowed: false,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bundled_ema6_extension_is_readable() {
        let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../../../apps/desktop/src-tauri/resources/extensions/ema6");
        if !path.is_dir() {
            return;
        }
        let info = read_manifest(&path).unwrap();
        assert_eq!(info.id, "ema6");
        assert_eq!(info.kind, "indicator");
        assert_eq!(info.abi_name, "tqsdk-indicator");
    }
}
