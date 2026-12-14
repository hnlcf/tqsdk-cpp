use std::fmt;
use std::net::IpAddr;
use std::path::{Path, PathBuf};
use std::time::Duration;

use serde::Deserialize;
use thiserror::Error;
use tqsdk_ipc::TlsOptions;

#[derive(Debug, Error)]
pub enum AgentConfigError {
    #[error("io: {0}")]
    Io(#[from] std::io::Error),
    #[error("toml: {0}")]
    Toml(#[from] toml::de::Error),
    #[error("invalid agent config: {0}")]
    Invalid(String),
}

#[derive(Debug, Clone)]
pub enum AgentTransport {
    Uds(PathBuf),
    Tcp(String),
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub enum AgentSupervision {
    #[default]
    Process,
    Systemd,
}

#[derive(Clone)]
pub struct AgentConfig {
    pub id: String,
    pub token: String,
    pub token_file: Option<PathBuf>,
    pub state_dir: PathBuf,
    pub gateway_bin: PathBuf,
    pub restart_delay: Duration,
    pub log_max_bytes: u64,
    pub log_keep_files: usize,
    pub supervision: AgentSupervision,
    pub transport: AgentTransport,
    pub tls: Option<TlsOptions>,
}

impl fmt::Debug for AgentConfig {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("AgentConfig")
            .field("id", &self.id)
            .field(
                "token",
                &if self.token.is_empty() {
                    ""
                } else {
                    "<redacted>"
                },
            )
            .field("token_file", &self.token_file)
            .field("state_dir", &self.state_dir)
            .field("gateway_bin", &self.gateway_bin)
            .field("restart_delay", &self.restart_delay)
            .field("log_max_bytes", &self.log_max_bytes)
            .field("log_keep_files", &self.log_keep_files)
            .field("supervision", &self.supervision)
            .field("transport", &self.transport)
            .field("tls", &self.tls.is_some())
            .finish()
    }
}

#[derive(Debug, Deserialize, Default)]
struct AgentFile {
    #[serde(default)]
    agent: AgentSection,
}

#[derive(Debug, Deserialize, Default)]
struct AgentSection {
    #[serde(default)]
    id: String,
    #[serde(default)]
    socket: String,
    #[serde(default)]
    bind: String,
    #[serde(default)]
    token: String,
    #[serde(default)]
    token_file: String,
    #[serde(default)]
    state_dir: String,
    #[serde(default)]
    gateway_bin: String,
    #[serde(default)]
    restart_delay_ms: Option<u64>,
    #[serde(default)]
    log_max_bytes: Option<u64>,
    #[serde(default)]
    log_keep_files: Option<usize>,
    #[serde(default)]
    supervision: Option<String>,
    #[serde(default)]
    tls: Option<TlsSection>,
}

#[derive(Debug, Deserialize, Default)]
struct TlsSection {
    #[serde(default)]
    enabled: bool,
    #[serde(default)]
    ca_file: String,
    #[serde(default)]
    cert_file: String,
    #[serde(default)]
    key_file: String,
    #[serde(default)]
    server_name: String,
    #[serde(default = "default_true")]
    verify_peer: bool,
    #[serde(default = "default_true")]
    require_client_cert: bool,
}

fn default_true() -> bool {
    true
}

impl AgentConfig {
    pub fn load(path: impl AsRef<Path>) -> Result<Self, AgentConfigError> {
        let mut path = path.as_ref().to_path_buf();
        if path.is_dir() {
            path = path.join("agent.toml");
        }
        let text = std::fs::read_to_string(&path)?;
        let file: AgentFile = toml::from_str(&text)?;
        let section = file.agent;
        let id = if section.id.is_empty() {
            "local".to_string()
        } else {
            section.id.clone()
        };
        if !valid_id(&id) {
            return Err(AgentConfigError::Invalid(format!(
                "agent.id '{id}' contains unsupported characters"
            )));
        }
        let state_dir = if section.state_dir.is_empty() {
            return Err(AgentConfigError::Invalid(
                "agent.state_dir is required".to_string(),
            ));
        } else {
            PathBuf::from(section.state_dir)
        };
        let gateway_bin = if section.gateway_bin.is_empty() {
            return Err(AgentConfigError::Invalid(
                "agent.gateway_bin is required".to_string(),
            ));
        } else {
            PathBuf::from(section.gateway_bin)
        };
        let restart_delay = Duration::from_millis(section.restart_delay_ms.unwrap_or(1000).max(50));
        let mut token = section.token;
        let mut token_file = None;
        if !section.token_file.trim().is_empty() {
            let path = PathBuf::from(section.token_file.trim());
            let text = std::fs::read_to_string(&path).map_err(|error| {
                AgentConfigError::Invalid(format!(
                    "read agent.token_file '{}': {error}",
                    path.display()
                ))
            })?;
            let value = text.trim().to_string();
            if value.is_empty() {
                return Err(AgentConfigError::Invalid(format!(
                    "agent.token_file '{}' is empty",
                    path.display()
                )));
            }
            token = value;
            token_file = Some(path);
        }
        let log_max_bytes = section.log_max_bytes.unwrap_or(10 * 1024 * 1024);
        let log_keep_files = section.log_keep_files.unwrap_or(3).min(20);
        let supervision = match section.supervision.as_deref().unwrap_or("process") {
            "process" | "" => AgentSupervision::Process,
            "systemd" => AgentSupervision::Systemd,
            other => {
                return Err(AgentConfigError::Invalid(format!(
                    "agent.supervision '{other}' is not supported (use process or systemd)"
                )));
            }
        };
        let (transport, loopback) = if !section.socket.is_empty() && !section.bind.is_empty() {
            return Err(AgentConfigError::Invalid(
                "set only one of agent.socket or agent.bind".to_string(),
            ));
        } else if !section.socket.is_empty() {
            (AgentTransport::Uds(PathBuf::from(section.socket)), true)
        } else if !section.bind.is_empty() {
            let host = section.bind.rsplit_once(':').map(|(h, _)| h).unwrap_or("");
            let loopback = is_loopback_host(host.trim_matches(['[', ']']));
            (AgentTransport::Tcp(section.bind), loopback)
        } else {
            return Err(AgentConfigError::Invalid(
                "agent.socket or agent.bind is required".to_string(),
            ));
        };
        let tls = match section.tls {
            Some(tls) if tls.enabled => {
                if tls.ca_file.is_empty() || tls.cert_file.is_empty() || tls.key_file.is_empty() {
                    return Err(AgentConfigError::Invalid(
                        "agent.tls requires ca_file, cert_file and key_file".to_string(),
                    ));
                }
                if !loopback && !tls.require_client_cert {
                    return Err(AgentConfigError::Invalid(
                        "non-loopback agent TCP requires agent.tls.require_client_cert = true"
                            .to_string(),
                    ));
                }
                Some(TlsOptions {
                    ca_file: PathBuf::from(&tls.ca_file),
                    cert_file: PathBuf::from(&tls.cert_file),
                    key_file: PathBuf::from(&tls.key_file),
                    server_name: if tls.server_name.is_empty() {
                        "localhost".to_string()
                    } else {
                        tls.server_name
                    },
                    verify_peer: tls.verify_peer,
                    require_client_cert: tls.require_client_cert,
                })
            }
            _ => None,
        };
        if matches!(transport, AgentTransport::Tcp(_)) && token.trim().is_empty() {
            return Err(AgentConfigError::Invalid(
                "agent.token or agent.token_file is required for TCP agent transport".to_string(),
            ));
        }
        if !loopback && tls.is_none() {
            return Err(AgentConfigError::Invalid(
                "non-loopback agent bind requires agent.tls".to_string(),
            ));
        }
        Ok(Self {
            id,
            token,
            token_file,
            state_dir,
            gateway_bin,
            restart_delay,
            log_max_bytes,
            log_keep_files,
            supervision,
            transport,
            tls,
        })
    }
}

fn is_loopback_host(host: &str) -> bool {
    host.eq_ignore_ascii_case("localhost")
        || host
            .parse::<IpAddr>()
            .map(|address| address.is_loopback())
            .unwrap_or(false)
}

pub fn valid_id(id: &str) -> bool {
    !id.is_empty()
        && id.len() <= 64
        && id
            .chars()
            .all(|ch| ch.is_ascii_alphanumeric() || ch == '-' || ch == '_' || ch == '.')
}
