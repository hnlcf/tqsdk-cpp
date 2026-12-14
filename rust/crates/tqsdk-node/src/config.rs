use std::collections::{BTreeMap, HashSet};
use std::fmt;
use std::path::{Path, PathBuf};
use std::time::Duration;

use serde::Deserialize;
use thiserror::Error;
use tqsdk_ipc::{FrameEncoding, TlsOptions, Transport};

use tqsdk_catalog::{CatalogConfig, SourceConfig};
use tqsdk_serve::ServeSettings;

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
}

#[derive(Debug, Clone)]
pub struct AccountRuntime {
    pub id: String,
    pub ipc: IpcRuntimeConfig,
}

#[derive(Debug)]
pub struct LoadedConfig {
    pub primary_account: String,
    pub ipc: IpcRuntimeConfig,
    pub accounts: Vec<AccountRuntime>,
    pub serve: ServeSettings,
    pub catalog: CatalogConfig,
    pub source: PathBuf,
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
    if file.accounts.is_empty() {
        return Err(ConfigError::Invalid(
            "at least one [[accounts]] entry is required".to_string(),
        ));
    }
    let primary = if file.primary_account.is_empty() {
        file.accounts[0].id.clone()
    } else {
        file.primary_account.clone()
    };
    let account = file
        .accounts
        .iter()
        .find(|account| account.id == primary)
        .ok_or_else(|| ConfigError::Invalid(format!("primary_account '{primary}' not found")))?;
    if account.ipc.is_empty() {
        return Err(ConfigError::Invalid(format!(
            "account '{}' requires ipc key",
            account.id
        )));
    }
    let ipc_file = match file.ipc.get(&account.ipc) {
        Some(ipc_file) => ipc_file.clone(),
        None => load_ipc_group(&path, &account.ipc)?,
    };
    let ipc = build_ipc_runtime(&ipc_file)?;

    let account_ids: Vec<String> = file.accounts.iter().map(|entry| entry.id.clone()).collect();
    let mut serve = ServeSettings {
        primary_account: primary.clone(),
        default_account: primary.clone(),
        node_name: ipc_file
            .name
            .clone()
            .unwrap_or_else(|| "rust-node".to_string()),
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
    })
}

fn build_accounts(
    path: &Path,
    entries: &[AccountEntry],
    ipc: &BTreeMap<String, IpcFile>,
) -> Result<Vec<AccountRuntime>, ConfigError> {
    let mut out = Vec::with_capacity(entries.len());
    for entry in entries {
        if entry.id.is_empty() || entry.ipc.is_empty() {
            return Err(ConfigError::Invalid(
                "each account requires non-empty id and ipc".to_string(),
            ));
        }
        let ipc_file = match ipc.get(&entry.ipc) {
            Some(file) => file.clone(),
            None => load_ipc_group(path, &entry.ipc)?,
        };
        out.push(AccountRuntime {
            id: entry.id.clone(),
            ipc: build_ipc_runtime(&ipc_file)?,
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
