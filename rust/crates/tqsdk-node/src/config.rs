use std::collections::{BTreeMap, HashSet};
use std::fmt;
use std::path::{Path, PathBuf};
use std::time::Duration;

use serde::Deserialize;
use thiserror::Error;
use tqsdk_ipc::{FrameEncoding, TlsOptions, Transport};

use tqsdk_agent::{GatewayEndpoint, GatewayRole};
use tqsdk_catalog::{CatalogConfig, SourceConfig};
use tqsdk_serve::ServeSettings;

use crate::registry::{ClientTlsConfig, GatewayOwnership, GatewayRecord, HostRecord};

#[derive(Debug, Error)]
pub enum ConfigError {
    #[error("io: {0}")]
    Io(#[from] std::io::Error),
    #[error("toml: {0}")]
    Toml(#[from] toml::de::Error),
    #[error("invalid config: {0}")]
    Invalid(String),
}

#[derive(Debug, Deserialize, Default)]
struct NodeFile {
    #[serde(default)]
    primary_account: String,
    #[serde(default)]
    accounts: Vec<AccountEntry>,
    #[serde(default)]
    ipc: BTreeMap<String, IpcFile>,
    #[serde(default)]
    serve: ServeFile,
    #[serde(default)]
    cache: CacheFile,
    #[serde(default)]
    admin: AdminFile,
    #[serde(default)]
    manager: ManagerFile,
    #[serde(default)]
    hosts: Vec<HostEntryFile>,
    #[serde(default)]
    gateways: Vec<GatewayEntryFile>,
}

#[derive(Debug, Deserialize, Default)]
struct AdminFile {
    #[serde(default)]
    enabled: bool,
    #[serde(default)]
    bind: Option<String>,
    #[serde(default)]
    port: Option<u16>,
    #[serde(default)]
    token: String,
}

#[derive(Debug, Deserialize, Default)]
struct ManagerFile {
    #[serde(default)]
    enabled: Option<bool>,
    #[serde(default)]
    registry_file: Option<String>,
    #[serde(default)]
    shared_md_gateway: String,
    #[serde(default)]
    controller_id: String,
}

#[derive(Debug, Deserialize, Default)]
struct HostEntryFile {
    #[serde(default)]
    id: String,
    #[serde(default)]
    socket: String,
    #[serde(default)]
    url: String,
    #[serde(default)]
    token: String,
    #[serde(default)]
    agent_tls: Option<ClientTlsConfig>,
    #[serde(default)]
    gateway_tls: Option<ClientTlsConfig>,
}

#[derive(Debug, Deserialize)]
struct GatewayEntryFile {
    id: String,
    role: GatewayRole,
    #[serde(default)]
    ownership: String,
    #[serde(default)]
    host: String,
    #[serde(default)]
    endpoint: String,
    #[serde(default)]
    tls: Option<ClientTlsConfig>,
    #[serde(default)]
    gateway_kind: Option<String>,
}

#[derive(Clone)]
pub struct AdminConfig {
    pub enabled: bool,
    pub bind: String,
    pub port: u16,
    pub token: String,
}

impl fmt::Debug for AdminConfig {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("AdminConfig")
            .field("enabled", &self.enabled)
            .field("bind", &self.bind)
            .field("port", &self.port)
            .field("token", &redacted_secret(&self.token))
            .finish()
    }
}

impl Default for AdminConfig {
    fn default() -> Self {
        Self {
            enabled: false,
            bind: "127.0.0.1".to_string(),
            port: 18084,
            token: String::new(),
        }
    }
}

#[derive(Debug, Clone)]
pub struct ManagerConfig {
    pub enabled: bool,
    pub registry_file: PathBuf,
    pub shared_md_gateway: String,
    pub controller_id: String,
}

impl Default for ManagerConfig {
    fn default() -> Self {
        Self {
            enabled: false,
            registry_file: PathBuf::from("run/registry.json"),
            shared_md_gateway: String::new(),
            controller_id: String::new(),
        }
    }
}

#[derive(Debug, Deserialize, Default)]
struct CacheFile {
    #[serde(default)]
    instruments: Option<SourceFile>,
    #[serde(default)]
    continuous: Option<SourceFile>,
    #[serde(default)]
    holiday: Option<SourceFile>,
}

#[derive(Debug, Deserialize, Default)]
struct SourceFile {
    #[serde(default)]
    enabled: Option<bool>,
    #[serde(default)]
    file: Option<String>,
    #[serde(default)]
    url: Option<String>,
    #[serde(default)]
    refresh_interval_sec: Option<u64>,
    #[serde(default)]
    initial_delay_sec: Option<u64>,
}

#[derive(Debug, Deserialize, Default)]
struct AccountEntry {
    #[serde(default)]
    id: String,
    #[serde(default)]
    ipc: String,
    #[serde(default)]
    td_gateway: String,
    #[serde(default)]
    md_gateway: String,
    #[serde(default)]
    label: String,
}

#[derive(Debug, Clone, Copy, Deserialize)]
#[serde(rename_all = "lowercase")]
enum TransportKind {
    Uds,
    Tcp,
}

#[derive(Debug, Clone, Copy, Deserialize, Default)]
#[serde(rename_all = "lowercase")]
enum EncodingKind {
    Json,
    #[default]
    Msgpack,
}

#[derive(Debug, Clone, Deserialize, Default)]
struct IpcFile {
    #[serde(default)]
    name: Option<String>,
    #[serde(default)]
    transport: Option<TransportKind>,
    #[serde(default)]
    socket: Option<String>,
    #[serde(default)]
    tcp_host: Option<String>,
    #[serde(default)]
    tcp_port: Option<u16>,
    #[serde(default)]
    encoding: EncodingKind,
    #[serde(default)]
    handshake_timeout_ms: Option<u64>,
    #[serde(default)]
    heartbeat_interval_ms: Option<u64>,
    #[serde(default)]
    heartbeat_timeout_ms: Option<u64>,
    #[serde(default)]
    tls: Option<TlsFile>,
}

#[derive(Debug, Clone, Deserialize, Default)]
struct TlsFile {
    #[serde(default)]
    enabled: bool,
    #[serde(default)]
    ca_file: String,
    #[serde(default)]
    cert_file: String,
    #[serde(default)]
    key_file: String,
    #[serde(default)]
    node_cert_file: String,
    #[serde(default)]
    node_key_file: String,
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

#[derive(Deserialize, Default)]
struct ServeFile {
    #[serde(default)]
    symbols: Vec<String>,
    #[serde(default)]
    auth: Option<AuthFile>,
    #[serde(default)]
    bind: Option<String>,
    #[serde(default)]
    port: Option<u16>,
    #[serde(default)]
    ws: Option<WsFile>,
    #[serde(default)]
    archive_url: String,
    #[serde(default)]
    archive_token: String,
    #[serde(default)]
    archive_tls: Option<ClientTlsConfig>,
}

#[derive(Deserialize, Default)]
struct AuthFile {
    #[serde(default)]
    enabled: bool,
    #[serde(default)]
    token: String,
}

fn redacted_secret(value: &str) -> &'static str {
    if value.is_empty() { "" } else { "<redacted>" }
}

impl fmt::Debug for AuthFile {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("AuthFile")
            .field("enabled", &self.enabled)
            .field("token", &redacted_secret(&self.token))
            .finish()
    }
}

impl fmt::Debug for ServeFile {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("ServeFile")
            .field("symbols", &self.symbols)
            .field("auth", &self.auth)
            .field("bind", &self.bind)
            .field("port", &self.port)
            .field("ws", &self.ws)
            .field("archive_url", &self.archive_url)
            .field("archive_token", &redacted_secret(&self.archive_token))
            .field("archive_tls", &self.archive_tls.is_some())
            .finish()
    }
}

#[derive(Debug, Deserialize, Default)]
struct WsFile {
    #[serde(default)]
    path: Option<String>,
    #[serde(default)]
    heartbeat_interval_ms: Option<i64>,
    #[serde(default)]
    max_clients: Option<usize>,
    #[serde(default)]
    max_queue: Option<usize>,
    #[serde(default)]
    max_queue_bytes: Option<usize>,
    #[serde(default)]
    slow_consumer_close_after: Option<usize>,
    #[serde(default)]
    binary: Option<bool>,
}

#[derive(Debug, Clone)]
pub struct IpcRuntimeConfig {
    pub transport: Transport,
    pub encoding: FrameEncoding,
    pub handshake_timeout: Duration,
    pub heartbeat_interval: Duration,
    pub heartbeat_timeout: Duration,
    pub name: String,
    pub tls: Option<TlsOptions>,
    /// Stable identity of this node, sent in IPC Hello frames. Trading
    /// gateways use it to enforce a single-controller lease.
    pub controller_id: String,
    /// Expected gateway identity for remote/agent-managed links. Empty allows
    /// legacy gateways that do not advertise an id.
    pub gateway_id: String,
}

#[derive(Debug, Clone)]
pub struct AccountRuntime {
    pub id: String,
    pub ipc: IpcRuntimeConfig,
    pub td_gateway: String,
    pub md_gateway: String,
    pub label: String,
}

#[derive(Debug)]
pub struct LoadedConfig {
    pub primary_account: String,
    pub ipc: IpcRuntimeConfig,
    pub accounts: Vec<AccountRuntime>,
    pub serve: ServeSettings,
    pub catalog: CatalogConfig,
    pub source: PathBuf,
    pub admin: AdminConfig,
    pub manager: ManagerConfig,
    pub hosts: Vec<HostRecord>,
    pub gateways: Vec<GatewayRecord>,
}

pub fn load(path: impl AsRef<Path>) -> Result<LoadedConfig, ConfigError> {
    let mut path = path.as_ref().to_path_buf();
    if path.is_dir() {
        path = path.join("node.toml");
    }
    tracing::debug!(path = %path.display(), "loading node configuration");
    let root = load_document(&path)?;
    let file: NodeFile = root
        .try_into()
        .map_err(|error| ConfigError::Invalid(format!("invalid node config: {error}")))?;

    let auth_token = match file.serve.auth.as_ref() {
        Some(auth) if auth.enabled && auth.token.trim().is_empty() => {
            return Err(ConfigError::Invalid(
                "serve.auth.enabled requires a non-empty serve.auth.token".to_string(),
            ));
        }
        Some(auth) if auth.enabled => Some(auth.token.clone()),
        _ => None,
    };
    if file.admin.enabled && file.admin.token.trim().is_empty() {
        return Err(ConfigError::Invalid(
            "admin.enabled requires a non-empty admin.token".to_string(),
        ));
    }
    let manager_enabled = file.manager.enabled.unwrap_or_else(|| {
        file.admin.enabled
            || !file.hosts.is_empty()
            || !file.gateways.is_empty()
            || file
                .accounts
                .iter()
                .any(|account| !account.td_gateway.is_empty())
    });
    if file.accounts.is_empty() && !manager_enabled {
        return Err(ConfigError::Invalid(
            "at least one [[accounts]] entry is required".to_string(),
        ));
    }
    if manager_enabled
        && file
            .accounts
            .iter()
            .any(|account| account.id.is_empty() || account.td_gateway.is_empty())
    {
        return Err(ConfigError::Invalid(
            "manager mode requires every account to have id and td_gateway".to_string(),
        ));
    }
    let primary = if file.primary_account.is_empty() {
        file.accounts
            .first()
            .map(|account| account.id.clone())
            .unwrap_or_else(|| "default".to_string())
    } else {
        file.primary_account.clone()
    };
    if !file.accounts.is_empty() && !file.accounts.iter().any(|account| account.id == primary) {
        return Err(ConfigError::Invalid(format!(
            "primary_account '{primary}' not found"
        )));
    }
    let primary_entry = file.accounts.iter().find(|account| account.id == primary);
    let ipc_file = match primary_entry {
        Some(account) if account.ipc.is_empty() => None,
        Some(account) => Some(match file.ipc.get(&account.ipc) {
            Some(ipc_file) => ipc_file.clone(),
            None => load_ipc_group(&path, &account.ipc)?,
        }),
        None => None,
    };
    let ipc = match ipc_file.as_ref() {
        Some(file) => build_ipc_runtime(file)?,
        None => dummy_ipc_runtime(),
    };

    let mut admin = AdminConfig {
        enabled: file.admin.enabled,
        bind: file
            .admin
            .bind
            .clone()
            .unwrap_or_else(|| "127.0.0.1".to_string()),
        port: file.admin.port.unwrap_or(18084),
        token: file.admin.token.clone(),
    };
    if !admin.enabled {
        admin.token.clear();
    }
    if admin.enabled && !is_loopback_bind(&admin.bind) {
        return Err(ConfigError::Invalid(
            "admin.bind must be a loopback address; use an SSH tunnel or a TLS reverse proxy for remote admin access".to_string(),
        ));
    }
    let mut manager = ManagerConfig {
        enabled: manager_enabled,
        registry_file: PathBuf::from(
            file.manager
                .registry_file
                .clone()
                .unwrap_or_else(|| "run/registry.json".to_string()),
        ),
        shared_md_gateway: file.manager.shared_md_gateway.clone(),
        controller_id: file.manager.controller_id.clone(),
    };
    let ipc_name = ipc_file
        .as_ref()
        .and_then(|file| file.name.clone())
        .unwrap_or_else(|| "rust-node".to_string());
    if manager.controller_id.is_empty() {
        manager.controller_id = ipc_name.clone();
    }

    let mut hosts = Vec::new();
    let mut seen_hosts = HashSet::new();
    for entry in &file.hosts {
        if entry.id.is_empty() || !seen_hosts.insert(entry.id.clone()) {
            return Err(ConfigError::Invalid(
                "each [[hosts]] entry requires a unique non-empty id".to_string(),
            ));
        }
        if entry.socket.is_empty() == entry.url.is_empty() {
            return Err(ConfigError::Invalid(format!(
                "host '{}' requires exactly one of socket or url",
                entry.id
            )));
        }
        if entry.url.starts_with("https://") && entry.agent_tls.is_none() {
            return Err(ConfigError::Invalid(format!(
                "host '{}' uses https url and requires agent_tls",
                entry.id
            )));
        }
        hosts.push(HostRecord {
            id: entry.id.clone(),
            socket: entry.socket.clone(),
            url: entry.url.clone(),
            token: entry.token.clone(),
            agent_tls: entry.agent_tls.clone(),
            gateway_tls: entry.gateway_tls.clone(),
        });
    }
    let mut gateways = Vec::new();
    let mut seen_gateways = HashSet::new();
    for entry in &file.gateways {
        if entry.id.is_empty() || !seen_gateways.insert(entry.id.clone()) {
            return Err(ConfigError::Invalid(
                "each [[gateways]] entry requires a unique non-empty id".to_string(),
            ));
        }
        let ownership = match entry.ownership.to_ascii_lowercase().as_str() {
            "" | "external" => GatewayOwnership::External,
            "managed" => {
                return Err(ConfigError::Invalid(format!(
                    "managed gateway '{}' must be created via admin API or registry file",
                    entry.id
                )));
            }
            other => {
                return Err(ConfigError::Invalid(format!(
                    "gateway '{}' has unsupported ownership '{other}'",
                    entry.id
                )));
            }
        };
        if entry.endpoint.trim().is_empty() {
            return Err(ConfigError::Invalid(format!(
                "external gateway '{}' requires endpoint",
                entry.id
            )));
        }
        let mut endpoint = parse_external_endpoint(&entry.endpoint)?;
        if entry.tls.is_some() {
            endpoint.tls = true;
        }
        gateways.push(GatewayRecord {
            id: entry.id.clone(),
            role: entry.role,
            ownership,
            host: entry.host.clone(),
            endpoint: Some(endpoint),
            data_tls: entry.tls.clone(),
            gateway_kind: entry.gateway_kind.clone(),
        });
    }

    let account_ids: Vec<String> = file.accounts.iter().map(|entry| entry.id.clone()).collect();
    let mut serve = ServeSettings {
        primary_account: primary.clone(),
        default_account: primary.clone(),
        node_name: ipc_name.clone(),
        symbols: file.serve.symbols.clone(),
        auth_token,
        account_ids: account_ids.clone(),
        ..ServeSettings::default()
    };
    if let Some(bind) = file.serve.bind {
        serve.bind = bind;
    }
    if let Some(port) = file.serve.port {
        serve.port = port;
    }
    if !file.serve.archive_url.is_empty() {
        serve.archive_url = file.serve.archive_url;
    }
    if !file.serve.archive_token.is_empty() {
        serve.archive_token = Some(file.serve.archive_token);
    }
    if let Some(tls) = &file.serve.archive_tls {
        serve.archive_tls = tls.to_tls_options().map_err(ConfigError::Invalid)?;
    }
    if let Some(ws) = file.serve.ws {
        if let Some(path) = ws.path {
            serve.ws_path = path;
        }
        if let Some(interval) = ws.heartbeat_interval_ms {
            serve.heartbeat_interval_ms = interval;
        }
        if let Some(max_clients) = ws.max_clients {
            serve.max_clients = max_clients;
        }
        if let Some(max_queue) = ws.max_queue {
            serve.max_queue = max_queue;
        }
        if let Some(max_queue_bytes) = ws.max_queue_bytes {
            serve.max_queue_bytes = max_queue_bytes;
        }
        if let Some(after) = ws.slow_consumer_close_after {
            serve.slow_consumer_close_after = after;
        }
        if let Some(binary) = ws.binary {
            serve.ws_binary = binary;
        }
    }

    Ok(LoadedConfig {
        primary_account: primary,
        ipc,
        accounts: build_accounts(&path, &file.accounts, &file.ipc)?,
        serve,
        catalog: build_catalog(&file.cache),
        source: path,
        admin,
        manager,
        hosts,
        gateways,
    })
}

fn build_catalog(cache: &CacheFile) -> CatalogConfig {
    let mut config = CatalogConfig::default();
    apply_source(&mut config.symbols, cache.instruments.as_ref());
    apply_source(&mut config.continuous, cache.continuous.as_ref());
    apply_source(&mut config.holidays, cache.holiday.as_ref());
    config
}

fn apply_source(target: &mut SourceConfig, source: Option<&SourceFile>) {
    let Some(source) = source else {
        return;
    };
    if let Some(enabled) = source.enabled {
        target.enabled = enabled;
    }
    if let Some(file) = &source.file {
        target.file = PathBuf::from(file);
    }
    if let Some(url) = &source.url {
        target.url = url.clone();
    }
    if let Some(interval) = source.refresh_interval_sec {
        target.refresh_interval = Duration::from_secs(interval.max(60));
    }
    if let Some(delay) = source.initial_delay_sec {
        target.initial_delay = Duration::from_secs(delay);
    }
}

fn build_ipc_runtime(ipc_file: &IpcFile) -> Result<IpcRuntimeConfig, ConfigError> {
    let transport_kind = ipc_file.transport.unwrap_or_else(|| {
        if ipc_file.tcp_port.unwrap_or(0) > 0 {
            TransportKind::Tcp
        } else {
            TransportKind::Uds
        }
    });
    let transport =
        match transport_kind {
            TransportKind::Tcp => Transport::Tcp {
                host: ipc_file
                    .tcp_host
                    .clone()
                    .unwrap_or_else(|| "127.0.0.1".to_string()),
                port: ipc_file
                    .tcp_port
                    .ok_or_else(|| ConfigError::Invalid("tcp_port is required".to_string()))?,
            },
            TransportKind::Uds => Transport::Uds {
                socket: PathBuf::from(ipc_file.socket.clone().ok_or_else(|| {
                    ConfigError::Invalid("socket is required for uds".to_string())
                })?),
            },
        };
    let encoding = match ipc_file.encoding {
        EncodingKind::Json => FrameEncoding::Json,
        EncodingKind::Msgpack => FrameEncoding::MessagePack,
    };
    let tls = match ipc_file.tls.as_ref() {
        Some(tls) if tls.enabled => {
            let cert_file = if tls.node_cert_file.is_empty() {
                &tls.cert_file
            } else {
                &tls.node_cert_file
            };
            let key_file = if tls.node_key_file.is_empty() {
                &tls.key_file
            } else {
                &tls.node_key_file
            };
            if tls.ca_file.is_empty() || cert_file.is_empty() || key_file.is_empty() {
                return Err(ConfigError::Invalid(
                    "ipc.tls requires ca_file, cert_file/key_file or node_cert_file/node_key_file"
                        .to_string(),
                ));
            }
            Some(TlsOptions {
                ca_file: PathBuf::from(&tls.ca_file),
                cert_file: PathBuf::from(cert_file),
                key_file: PathBuf::from(key_file),
                server_name: if tls.server_name.is_empty() {
                    match &transport {
                        Transport::Tcp { host, .. } => host.clone(),
                        Transport::Uds { .. } => "localhost".to_string(),
                    }
                } else {
                    tls.server_name.clone()
                },
                verify_peer: tls.verify_peer,
                require_client_cert: tls.require_client_cert,
            })
        }
        _ => None,
    };
    Ok(IpcRuntimeConfig {
        transport,
        encoding,
        handshake_timeout: Duration::from_millis(ipc_file.handshake_timeout_ms.unwrap_or(5000)),
        heartbeat_interval: Duration::from_millis(ipc_file.heartbeat_interval_ms.unwrap_or(5000)),
        heartbeat_timeout: Duration::from_millis(ipc_file.heartbeat_timeout_ms.unwrap_or(15000)),
        name: ipc_file
            .name
            .clone()
            .unwrap_or_else(|| "rust-node".to_string()),
        tls,
        controller_id: String::new(),
        gateway_id: String::new(),
    })
}

fn build_accounts(
    path: &Path,
    entries: &[AccountEntry],
    ipc: &BTreeMap<String, IpcFile>,
) -> Result<Vec<AccountRuntime>, ConfigError> {
    let mut out = Vec::with_capacity(entries.len());
    for entry in entries {
        if entry.id.is_empty() {
            return Err(ConfigError::Invalid(
                "each account requires a non-empty id".to_string(),
            ));
        }
        if !entry.td_gateway.is_empty() {
            out.push(AccountRuntime {
                id: entry.id.clone(),
                ipc: dummy_ipc_runtime(),
                td_gateway: entry.td_gateway.clone(),
                md_gateway: entry.md_gateway.clone(),
                label: entry.label.clone(),
            });
            continue;
        }
        if entry.ipc.is_empty() {
            return Err(ConfigError::Invalid(format!(
                "account '{}' requires ipc or td_gateway",
                entry.id
            )));
        }
        let ipc_file = match ipc.get(&entry.ipc) {
            Some(file) => file.clone(),
            None => load_ipc_group(path, &entry.ipc)?,
        };
        out.push(AccountRuntime {
            id: entry.id.clone(),
            ipc: build_ipc_runtime(&ipc_file)?,
            td_gateway: String::new(),
            md_gateway: String::new(),
            label: entry.label.clone(),
        });
    }
    Ok(out)
}

fn load_document(path: &Path) -> Result<toml::Value, ConfigError> {
    let mut stack = HashSet::new();
    load_with_includes(path, &mut stack, 0)
}

fn load_with_includes(
    path: &Path,
    stack: &mut HashSet<String>,
    depth: usize,
) -> Result<toml::Value, ConfigError> {
    if depth > 32 {
        return Err(ConfigError::Invalid(format!(
            "config include depth exceeds 32: {}",
            path.display()
        )));
    }
    let normalized = std::fs::canonicalize(path).map_err(|error| {
        ConfigError::Invalid(format!(
            "config file not found: {} ({error})",
            path.display()
        ))
    })?;
    let key = normalized.display().to_string();
    if !stack.insert(key.clone()) {
        return Err(ConfigError::Invalid(format!(
            "config include cycle at '{}'",
            path.display()
        )));
    }
    let text = std::fs::read_to_string(path)?;
    let mut root: toml::Value = toml::from_str(&text)?;

    let includes = match root.get("include") {
        None => Vec::new(),
        Some(toml::Value::Table(include)) => {
            let files = include.get("files").ok_or_else(|| {
                ConfigError::Invalid(format!(
                    "[include].files must be an array in '{}'",
                    path.display()
                ))
            })?;
            let files = files.as_array().ok_or_else(|| {
                ConfigError::Invalid(format!(
                    "[include].files must be an array in '{}'",
                    path.display()
                ))
            })?;
            let mut out = Vec::new();
            for file in files {
                let file = file
                    .as_str()
                    .filter(|file| !file.is_empty())
                    .ok_or_else(|| {
                        ConfigError::Invalid(format!(
                            "[include].files entries must be non-empty strings in '{}'",
                            path.display()
                        ))
                    })?;
                let include_path = Path::new(file);
                out.push(if include_path.is_relative() {
                    path.parent()
                        .unwrap_or_else(|| Path::new("."))
                        .join(include_path)
                } else {
                    include_path.to_path_buf()
                });
            }
            out
        }
        Some(_) => {
            return Err(ConfigError::Invalid(format!(
                "[include] must be a table in '{}'",
                path.display()
            )));
        }
    };
    if let Some(table) = root.as_table_mut() {
        table.remove("include");
    }

    let mut merged = toml::Value::Table(toml::Table::new());
    for include in includes {
        merge_toml(&mut merged, load_with_includes(&include, stack, depth + 1)?);
    }
    merge_toml(&mut merged, root);
    stack.remove(&key);
    Ok(merged)
}

fn merge_toml(base: &mut toml::Value, overlay: toml::Value) {
    match (base, overlay) {
        (toml::Value::Table(base), toml::Value::Table(overlay)) => {
            for (key, value) in overlay {
                if let Some(existing) = base.get_mut(&key) {
                    merge_toml(existing, value);
                } else {
                    base.insert(key, value);
                }
            }
        }
        (base, overlay) => *base = overlay,
    }
}

fn load_ipc_group(config_path: &Path, key: &str) -> Result<IpcFile, ConfigError> {
    let mut name = key.to_string();
    if !name.ends_with(".toml") {
        name.push_str(".toml");
    }
    let group_path = config_path
        .parent()
        .unwrap_or_else(|| Path::new("."))
        .join("ipc")
        .join(name);
    if !group_path.is_file() {
        return Err(ConfigError::Invalid(format!(
            "ipc group '{key}' not found (looked for {})",
            group_path.display()
        )));
    }
    let root = load_document(&group_path)?;
    let group = root
        .get("ipc")
        .and_then(|ipc| ipc.get(key))
        .ok_or_else(|| {
            ConfigError::Invalid(format!(
                "ipc group '{key}' not found in {}",
                group_path.display()
            ))
        })?;
    group
        .clone()
        .try_into()
        .map_err(|error| ConfigError::Invalid(format!("invalid ipc group '{key}': {error}")))
}

fn is_loopback_bind(bind: &str) -> bool {
    let host = bind.trim_matches(['[', ']']);
    host.eq_ignore_ascii_case("localhost")
        || host
            .parse::<std::net::IpAddr>()
            .map(|address| address.is_loopback())
            .unwrap_or(false)
}

fn dummy_ipc_runtime() -> IpcRuntimeConfig {
    IpcRuntimeConfig {
        transport: tqsdk_ipc::Transport::Uds {
            socket: PathBuf::from("/tmp/tqsdk-node-unused.sock"),
        },
        encoding: FrameEncoding::MessagePack,
        handshake_timeout: Duration::from_secs(5),
        heartbeat_interval: Duration::from_secs(5),
        heartbeat_timeout: Duration::from_secs(15),
        name: "rust-node".to_string(),
        tls: None,
        controller_id: String::new(),
        gateway_id: String::new(),
    }
}

pub(crate) fn parse_external_endpoint(raw: &str) -> Result<GatewayEndpoint, ConfigError> {
    let value = raw.trim();
    if let Some(path) = value
        .strip_prefix("uds://")
        .or_else(|| value.strip_prefix("unix://"))
    {
        if path.is_empty() {
            return Err(ConfigError::Invalid(
                "uds endpoint path is empty".to_string(),
            ));
        }
        return Ok(GatewayEndpoint {
            transport: "uds".to_string(),
            socket: Some(path.to_string()),
            host: None,
            port: None,
            tls: false,
        });
    }
    if let Some(rest) = value.strip_prefix("tcp://") {
        let (host, port) = rest
            .rsplit_once(':')
            .ok_or_else(|| ConfigError::Invalid(format!("invalid tcp endpoint '{value}'")))?;
        let port: u16 = port
            .parse()
            .map_err(|_| ConfigError::Invalid(format!("invalid tcp endpoint port in '{value}'")))?;
        if host.is_empty() {
            return Err(ConfigError::Invalid(format!(
                "invalid tcp endpoint '{value}'"
            )));
        }
        return Ok(GatewayEndpoint {
            transport: "tcp".to_string(),
            socket: None,
            host: Some(host.trim_matches(['[', ']']).to_string()),
            port: Some(port),
            tls: false,
        });
    }
    Err(ConfigError::Invalid(format!(
        "endpoint '{value}' must start with uds://, unix:// or tcp://"
    )))
}

impl LoadedConfig {
    pub fn summary(&self) -> String {
        format!(
            "source={} account={} serve={}:{} ws={} transport={:?}",
            self.source.display(),
            self.primary_account,
            self.serve.bind,
            self.serve.port,
            self.serve.ws_path,
            self.ipc.transport
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn temp_dir(name: &str) -> PathBuf {
        let stamp = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .expect("clock")
            .as_nanos();
        let path = std::env::temp_dir().join(format!(
            "tqsdk-node-config-{}-{stamp}-{name}",
            std::process::id()
        ));
        std::fs::create_dir_all(&path).expect("temp dir");
        path
    }

    #[test]
    fn loads_typed_transport_encoding_and_serve_options() {
        let dir = temp_dir("valid");
        let path = dir.join("node.toml");
        std::fs::write(
            &path,
            r#"
primary_account = "main"
[[accounts]]
id = "main"
ipc = "gw-a"
[ipc.gw-a]
name = "gw-a"
transport = "tcp"
tcp_host = "127.0.0.1"
tcp_port = 4321
encoding = "json"
handshake_timeout_ms = 1000
heartbeat_interval_ms = 2000
heartbeat_timeout_ms = 3000
[serve]
bind = "127.0.0.1"
port = 19001
symbols = ["SHFE.rb2701", "DCE.i2701"]
[serve.ws]
path = "/socket"
heartbeat_interval_ms = 5000
max_clients = 12
max_queue = 34
max_queue_bytes = 5678
slow_consumer_close_after = 9
binary = true
"#,
        )
        .expect("write config");

        let loaded = load(&dir).expect("load directory");
        assert_eq!(loaded.primary_account, "main");
        assert_eq!(loaded.serve.port, 19001);
        assert_eq!(loaded.serve.ws_path, "/socket");
        assert_eq!(loaded.serve.heartbeat_interval_ms, 5000);
        assert_eq!(loaded.serve.max_clients, 12);
        assert_eq!(loaded.serve.max_queue, 34);
        assert_eq!(loaded.serve.max_queue_bytes, 5678);
        assert_eq!(loaded.serve.slow_consumer_close_after, 9);
        assert!(loaded.serve.ws_binary);
        assert_eq!(
            loaded.serve.symbols,
            vec!["SHFE.rb2701".to_string(), "DCE.i2701".to_string()]
        );
        assert!(matches!(
            loaded.ipc.transport,
            Transport::Tcp { ref host, port } if host == "127.0.0.1" && port == 4321
        ));
        assert!(matches!(loaded.ipc.encoding, FrameEncoding::Json));
        assert_eq!(loaded.ipc.handshake_timeout, Duration::from_millis(1000));
        std::fs::remove_dir_all(dir).ok();
    }

    #[test]
    fn rejects_unknown_transport_via_serde() {
        let dir = temp_dir("invalid-transport");
        let path = dir.join("node.toml");
        std::fs::write(
            &path,
            r#"
[[accounts]]
id = "main"
ipc = "gw-a"
[ipc.gw-a]
transport = "carrier-pigeon"
socket = "/tmp/unused.sock"
"#,
        )
        .expect("write config");
        let error = load(&path).expect_err("must reject unknown transport");
        assert!(matches!(
            error,
            ConfigError::Invalid(_) | ConfigError::Toml(_)
        ));
        std::fs::remove_dir_all(dir).ok();
    }

    #[test]
    fn manager_config_parses_and_admin_must_bind_loopback() {
        let dir = temp_dir("manager-admin");
        let path = dir.join("node.toml");
        let write = |bind: &str| {
            std::fs::write(
                &path,
                format!(
                    r#"
primary_account = "ctp-a"
[manager]
enabled = true
registry_file = "run/registry.json"
controller_id = "node-test"
shared_md_gateway = "md-main"
[admin]
enabled = true
bind = "{bind}"
port = 18084
token = "admin-secret"
[serve]
bind = "127.0.0.1"
port = 18081
[serve.archive_tls]
ca_file = "ca.pem"
cert_file = "node.pem"
key_file = "node.key"
server_name = "archive.internal"
[[hosts]]
id = "local"
socket = "run/agent.sock"
token = "agent-secret"
[[gateways]]
id = "md-main"
role = "md"
ownership = "external"
endpoint = "uds:///tmp/md.sock"
[[gateways]]
id = "td-a"
role = "td"
ownership = "external"
endpoint = "uds:///tmp/td.sock"
[[accounts]]
id = "ctp-a"
td_gateway = "td-a"
"#
                ),
            )
            .expect("write config");
        };
        write("0.0.0.0");
        let error = load(&path).expect_err("non-loopback admin must fail");
        assert!(error.to_string().contains("loopback"));
        write("127.0.0.1");
        let loaded = load(&path).expect("manager config");
        assert!(loaded.manager.enabled);
        assert_eq!(loaded.manager.controller_id, "node-test");
        assert_eq!(loaded.hosts.len(), 1);
        assert!(loaded.hosts[0].token == "agent-secret");
        assert_eq!(loaded.gateways.len(), 2);
        assert_eq!(loaded.accounts.len(), 1);
        assert_eq!(loaded.accounts[0].td_gateway, "td-a");
        assert!(loaded.serve.archive_tls.is_some());
        let debug = format!("{loaded:?}");
        assert!(!debug.contains("admin-secret"));
        assert!(!debug.contains("agent-secret"));
    }

    #[test]
    fn rejects_missing_primary_account() {
        let dir = temp_dir("missing-primary");
        let path = dir.join("node.toml");
        std::fs::write(
            &path,
            r#"
primary_account = "missing"
[[accounts]]
id = "main"
ipc = "gw-a"
[ipc.gw-a]
transport = "uds"
socket = "/tmp/gw.sock"
"#,
        )
        .expect("write config");
        let error = load(&path).expect_err("must reject missing primary");
        assert!(matches!(error, ConfigError::Invalid(_)));
        std::fs::remove_dir_all(dir).ok();
    }
    #[test]
    fn merges_included_ipc_table() {
        let dir = temp_dir("include");
        std::fs::create_dir_all(dir.join("shared")).expect("shared");
        std::fs::write(
            dir.join("node.toml"),
            r#"
include = { files = ["shared/ipc.toml"] }
primary_account = "main"
[[accounts]]
id = "main"
ipc = "gw-a"
[serve]
port = 19002
"#,
        )
        .expect("main");
        std::fs::write(
            dir.join("shared/ipc.toml"),
            r#"
[ipc.gw-a]
transport = "tcp"
tcp_host = "127.0.0.1"
tcp_port = 4321
encoding = "msgpack"
"#,
        )
        .expect("include");
        let loaded = load(&dir).expect("load with include");
        assert_eq!(loaded.serve.port, 19002);
        assert!(matches!(
            loaded.ipc.transport,
            Transport::Tcp { ref host, port } if host == "127.0.0.1" && port == 4321
        ));
        std::fs::remove_dir_all(dir).ok();
    }

    #[test]
    fn loads_external_ipc_group_file() {
        let dir = temp_dir("group-file");
        std::fs::create_dir_all(dir.join("ipc")).expect("ipc dir");
        std::fs::write(
            dir.join("node.toml"),
            r#"
primary_account = "main"
[[accounts]]
id = "main"
ipc = "gw-a"
"#,
        )
        .expect("main");
        std::fs::write(
            dir.join("ipc/gw-a.toml"),
            r#"
[ipc.gw-a]
transport = "uds"
socket = "/tmp/fixture-gw.sock"
encoding = "json"
"#,
        )
        .expect("group");
        let loaded = load(&dir).expect("load group file");
        assert!(matches!(
            loaded.ipc.transport,
            Transport::Uds { ref socket } if socket == Path::new("/tmp/fixture-gw.sock")
        ));
        assert!(matches!(loaded.ipc.encoding, FrameEncoding::Json));
        std::fs::remove_dir_all(dir).ok();
    }
    #[test]
    fn loads_ipc_tls_options() {
        let dir = temp_dir("tls");
        let path = dir.join("node.toml");
        std::fs::write(
            &path,
            r#"
[[accounts]]
id = "main"
ipc = "gw-a"
[ipc.gw-a]
transport = "tcp"
tcp_host = "127.0.0.1"
tcp_port = 4321
[ipc.gw-a.tls]
enabled = true
ca_file = "/tmp/ca.pem"
cert_file = "/tmp/node.pem"
key_file = "/tmp/node.key"
server_name = "gw.test"
verify_peer = true
require_client_cert = true
"#,
        )
        .expect("write config");
        let loaded = load(&path).expect("load TLS config");
        let tls = loaded.ipc.tls.expect("tls options");
        assert_eq!(tls.server_name, "gw.test");
        assert!(tls.verify_peer);
        assert!(tls.require_client_cert);
        std::fs::remove_dir_all(dir).ok();
    }
    #[test]
    fn loads_multiple_account_runtimes() {
        let dir = temp_dir("multi-account");
        let path = dir.join("node.toml");
        std::fs::write(
            &path,
            r#"
primary_account = "a"
[[accounts]]
id = "a"
ipc = "gw-a"
[[accounts]]
id = "b"
ipc = "gw-b"
[ipc.gw-a]
transport = "tcp"
tcp_port = 4001
[ipc.gw-b]
transport = "tcp"
tcp_port = 4002
"#,
        )
        .expect("write config");
        let loaded = load(&path).expect("load multi account");
        assert_eq!(loaded.primary_account, "a");
        assert_eq!(loaded.accounts.len(), 2);
        assert_eq!(loaded.accounts[1].id, "b");
        assert!(matches!(
            loaded.accounts[1].ipc.transport,
            Transport::Tcp { port: 4002, .. }
        ));
        std::fs::remove_dir_all(dir).ok();
    }

    #[test]
    fn config_debug_redacts_serve_tokens() {
        let file = ServeFile {
            auth: Some(AuthFile {
                enabled: true,
                token: "node-http-secret".into(),
            }),
            archive_token: "node-archive-secret".into(),
            ..ServeFile::default()
        };
        let text = format!("{file:?}");
        assert!(text.contains("<redacted>"));
        assert!(!text.contains("node-http-secret"));
        assert!(!text.contains("node-archive-secret"));
    }
}
