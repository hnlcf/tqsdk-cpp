use std::collections::BTreeMap;
use std::fmt;
use std::fs::OpenOptions;
use std::io::Write;
#[cfg(unix)]
use std::os::unix::fs::{OpenOptionsExt, PermissionsExt};
use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};
use tqsdk_agent::{GatewayEndpoint, GatewayRole};
use tqsdk_ipc::TlsOptions;

/// Client-side TLS configuration used for agent HTTPS and remote gateway IPC
/// connections. Paths refer to files on the node host.
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct ClientTlsConfig {
    #[serde(default)]
    pub ca_file: String,
    #[serde(default)]
    pub cert_file: String,
    #[serde(default)]
    pub key_file: String,
    #[serde(default)]
    pub server_name: String,
    #[serde(default)]
    pub verify_peer: Option<bool>,
    #[serde(default)]
    pub require_client_cert: Option<bool>,
}

impl ClientTlsConfig {
    pub fn is_configured(&self) -> bool {
        !self.ca_file.is_empty()
            || !self.cert_file.is_empty()
            || !self.key_file.is_empty()
            || !self.server_name.is_empty()
    }

    pub fn to_tls_options(&self) -> Result<Option<TlsOptions>, String> {
        if !self.is_configured() {
            return Ok(None);
        }
        let verify_peer = self.verify_peer.unwrap_or(true);
        if verify_peer && self.ca_file.is_empty() {
            return Err("TLS config requires ca_file when verify_peer is true".to_string());
        }
        if self.cert_file.is_empty() != self.key_file.is_empty() {
            return Err("TLS client identity requires both cert_file and key_file".to_string());
        }
        Ok(Some(TlsOptions {
            ca_file: PathBuf::from(&self.ca_file),
            cert_file: if self.cert_file.is_empty() {
                PathBuf::new()
            } else {
                PathBuf::from(&self.cert_file)
            },
            key_file: if self.key_file.is_empty() {
                PathBuf::new()
            } else {
                PathBuf::from(&self.key_file)
            },
            server_name: if self.server_name.is_empty() {
                "localhost".to_string()
            } else {
                self.server_name.clone()
            },
            verify_peer,
            require_client_cert: self.require_client_cert.unwrap_or(false),
        }))
    }
}

#[derive(Clone, Serialize, Deserialize, Default)]
pub struct HostRecord {
    pub id: String,
    /// Local UDS socket for an on-host agent.
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub socket: String,
    /// Base URL for a remote agent, e.g. https://10.0.0.12:18443.
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub url: String,
    /// Bearer token for the agent API. Never returned by admin GETs.
    #[serde(default)]
    pub token: String,
    /// TLS client config for an HTTPS agent endpoint.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub agent_tls: Option<ClientTlsConfig>,
    /// TLS client config for gateways managed on this host when their data
    /// endpoint uses TCP+TLS.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub gateway_tls: Option<ClientTlsConfig>,
}

impl fmt::Debug for HostRecord {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("HostRecord")
            .field("id", &self.id)
            .field("socket", &self.socket)
            .field("url", &self.url)
            .field(
                "token",
                &if self.token.is_empty() {
                    ""
                } else {
                    "<redacted>"
                },
            )
            .field("agent_tls", &self.agent_tls.is_some())
            .field("gateway_tls", &self.gateway_tls.is_some())
            .finish()
    }
}

impl HostRecord {
    pub fn redacted_json(&self) -> serde_json::Value {
        serde_json::json!({
            "id": self.id,
            "socket": self.socket,
            "url": self.url,
            "has_token": !self.token.is_empty(),
            "agent_tls": self.agent_tls,
            "gateway_tls": self.gateway_tls,
        })
    }
}

#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "lowercase")]
pub enum GatewayOwnership {
    Managed,
    External,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct GatewayRecord {
    pub id: String,
    pub role: GatewayRole,
    pub ownership: GatewayOwnership,
    /// Managed gateways belong to a host agent. External gateways leave this
    /// empty.
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub host: String,
    /// Last known or explicitly configured data endpoint.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub endpoint: Option<GatewayEndpoint>,
    /// TLS client config for external TCP+TLS gateways.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub data_tls: Option<ClientTlsConfig>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub gateway_kind: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AccountRecord {
    pub id: String,
    pub td_gateway: String,
    /// Optional per-account MD override; empty means use the node's shared MD
    /// gateway.
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub md_gateway: String,
    #[serde(default)]
    pub label: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, Default)]
pub struct Registry {
    #[serde(default)]
    pub hosts: BTreeMap<String, HostRecord>,
    #[serde(default)]
    pub gateways: BTreeMap<String, GatewayRecord>,
    #[serde(default)]
    pub accounts: BTreeMap<String, AccountRecord>,
    #[serde(default)]
    pub shared_md_gateway: String,
}

impl Registry {
    pub fn load(path: &Path) -> Result<Option<Self>, String> {
        if !path.exists() {
            return Ok(None);
        }
        #[cfg(unix)]
        if let Ok(metadata) = std::fs::metadata(path)
            && metadata.permissions().mode() & 0o077 != 0
        {
            tracing::warn!(path = %path.display(), "node registry has overly broad permissions");
        }
        let text = std::fs::read_to_string(path)
            .map_err(|error| format!("read registry {}: {error}", path.display()))?;
        let registry: Self = serde_json::from_str(&text)
            .map_err(|error| format!("parse registry {}: {error}", path.display()))?;
        Ok(Some(registry))
    }

    pub fn save(&self, path: &Path) -> Result<(), String> {
        if let Some(parent) = path.parent()
            && !parent.as_os_str().is_empty()
        {
            std::fs::create_dir_all(parent)
                .map_err(|error| format!("create registry dir {}: {error}", parent.display()))?;
            #[cfg(unix)]
            {
                let _ = std::fs::set_permissions(parent, std::fs::Permissions::from_mode(0o700));
            }
        }
        let temp = path.with_extension(format!("tmp.{}", std::process::id()));
        let bytes = serde_json::to_vec_pretty(self)
            .map_err(|error| format!("serialize registry: {error}"))?;
        let mut options = OpenOptions::new();
        options.create(true).truncate(true).write(true);
        #[cfg(unix)]
        options.mode(0o600);
        let mut file = options
            .open(&temp)
            .map_err(|error| format!("open registry temp {}: {error}", temp.display()))?;
        file.write_all(&bytes)
            .map_err(|error| format!("write registry temp {}: {error}", temp.display()))?;
        file.sync_all()
            .map_err(|error| format!("sync registry temp {}: {error}", temp.display()))?;
        #[cfg(unix)]
        std::fs::set_permissions(&temp, std::fs::Permissions::from_mode(0o600))
            .map_err(|error| format!("chmod registry temp: {error}"))?;
        std::fs::rename(&temp, path)
            .map_err(|error| format!("rename registry {}: {error}", path.display()))?;
        Ok(())
    }
}
