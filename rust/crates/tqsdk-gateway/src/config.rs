use std::collections::{BTreeMap, HashSet};
use std::fmt;
use std::path::{Path, PathBuf};
use std::time::Duration;

use serde::Deserialize;
use thiserror::Error;
use tqsdk_ipc::{FrameEncoding, TlsOptions, Transport};

#[derive(Debug, Error)]
pub enum ConfigError {
    #[error("io: {0}")]
    Io(#[from] std::io::Error),
    #[error("toml: {0}")]
    Toml(#[from] toml::de::Error),
    #[error("invalid config: {0}")]
    Invalid(String),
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

#[derive(Debug, Clone, Copy, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "lowercase")]
pub enum MdKind {
    None,
    Mock,
    Tq,
    Archive,
    Composite,
    Ctp,
    Remote,
}

#[derive(Debug, Clone, Copy, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "lowercase")]
pub enum TdKind {
    None,
    Sim,
    Mock,
    Tq,
    Ctp,
    Remote,
}

#[derive(Debug, Deserialize, Default)]
struct GatewayFile {
    #[serde(default)]
    gateway: GatewaySection,
    #[serde(default)]
    ipc: BTreeMap<String, IpcFile>,
    #[serde(default)]
    md: MdFile,
    #[serde(default)]
    td: TdFile,
    #[serde(default)]
    runtime: RuntimeFile,
}

#[derive(Debug, Deserialize, Default)]
struct GatewaySection {
    #[serde(default)]
    ipc: String,
    /// Stable identity advertised in IPC Hello/HelloAck frames.
    #[serde(default)]
    id: String,
    /// Optional controller lease owner. When set, only this node identity may
    /// attach (used for cross-machine TD gateways).
    #[serde(default)]
    controller_id: String,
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
    gateway_cert_file: String,
    #[serde(default)]
    gateway_key_file: String,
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

#[derive(Debug, Deserialize, Default)]
struct MdFile {
    #[serde(default)]
    kind: Option<MdKind>,
    #[serde(default)]
    mock: Option<MockMdFile>,
    #[serde(default)]
    tq: Option<TqMdFile>,
}

#[derive(Debug, Clone, Deserialize)]
pub struct MockMdFile {
    #[serde(default = "default_symbol")]
    pub symbol: String,
    #[serde(default = "default_price")]
    pub price: f64,
    #[serde(default = "default_interval")]
    pub interval_ms: u64,
    #[serde(default = "default_volume")]
    pub volume: u64,
}

impl Default for MockMdFile {
    fn default() -> Self {
        Self {
            symbol: default_symbol(),
            price: default_price(),
            interval_ms: default_interval(),
            volume: default_volume(),
        }
    }
}

fn default_symbol() -> String {
    "SHFE.rb2701".to_string()
}
fn default_price() -> f64 {
    3800.0
}
fn default_interval() -> u64 {
    200
}
fn default_volume() -> u64 {
    42
}

#[allow(dead_code)]
#[derive(Debug, Clone, Deserialize, Default)]
pub struct TqMdFile {
    #[serde(default = "default_tq_host")]
    pub host: String,
    #[serde(default = "default_tq_port")]
    pub port: String,
    #[serde(default = "default_tq_path")]
    pub path: String,
}

fn default_tq_host() -> String {
    tqsdk_tq::endpoint::default_tq_host()
}
fn default_tq_port() -> String {
    tqsdk_tq::endpoint::default_tq_port()
}
fn default_tq_path() -> String {
    tqsdk_tq::endpoint::default_tq_path()
}

#[derive(Debug, Deserialize, Default)]
struct TdFile {
    #[serde(default)]
    kind: Option<TdKind>,
    #[serde(default)]
    sim: Option<SimTdFile>,
    #[serde(default)]
    tq: Option<TqTdFile>,
    #[serde(default)]
    ctp: Option<CtpTdFile>,
}

#[derive(Debug, Clone, Deserialize)]
pub struct SimTdFile {
    #[serde(default = "default_balance")]
    pub initial_balance: f64,
    #[serde(default)]
    pub specs: BTreeMap<String, SimSpecFile>,
    #[serde(default)]
    pub last_prices: BTreeMap<String, f64>,
}

impl Default for SimTdFile {
    fn default() -> Self {
        Self {
            initial_balance: default_balance(),
            specs: BTreeMap::new(),
            last_prices: BTreeMap::new(),
        }
    }
}

fn default_balance() -> f64 {
    1_000_000.0
}

#[allow(dead_code)]
#[derive(Debug, Clone, Deserialize)]
pub struct SimSpecFile {
    #[serde(default = "default_multiplier")]
    pub volume_multiple: f64,
    #[serde(default = "default_tick")]
    pub price_tick: f64,
    #[serde(default = "default_margin_rate")]
    pub margin_rate: f64,
}

impl Default for SimSpecFile {
    fn default() -> Self {
        Self {
            volume_multiple: default_multiplier(),
            price_tick: default_tick(),
            margin_rate: default_margin_rate(),
        }
    }
}

fn default_multiplier() -> f64 {
    10.0
}
fn default_tick() -> f64 {
    1.0
}
fn default_margin_rate() -> f64 {
    0.1
}

fn redacted_secret(value: &str) -> &'static str {
    if value.is_empty() { "" } else { "<redacted>" }
}

#[allow(dead_code)]
#[derive(Clone, Deserialize, Default)]
pub struct TqTdFile {
    #[serde(default)]
    pub broker_name: String,
    #[serde(default)]
    pub account_id: String,
    #[serde(default)]
    pub password: String,
    #[serde(default)]
    pub broker_id: String,
    #[serde(default)]
    pub front_url: String,
    #[serde(default)]
    pub td_url: String,
}

impl fmt::Debug for TqTdFile {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("TqTdFile")
            .field("broker_name", &self.broker_name)
            .field("account_id", &self.account_id)
            .field("password", &redacted_secret(&self.password))
            .field("broker_id", &self.broker_id)
            .field("front_url", &self.front_url)
            .field("td_url", &self.td_url)
            .finish()
    }
}

#[allow(dead_code)]
#[derive(Clone, Deserialize, Default)]
pub struct CtpTdFile {
    #[serde(default)]
    pub front: String,
    #[serde(default)]
    pub md_front: String,
    #[serde(default)]
    pub td_front: String,
    #[serde(default)]
    pub broker_id: String,
    #[serde(default)]
    pub user_id: String,
    #[serde(default)]
    pub password: String,
    #[serde(default)]
    pub auth_code: String,
    #[serde(default)]
    pub app_id: String,
    #[serde(default)]
    pub flow_path: String,
    #[serde(default = "default_order_interval_ms")]
    pub order_interval_ms: u64,
    #[serde(default = "default_front_timeout_ms")]
    pub front_timeout_ms: u64,
}

impl fmt::Debug for CtpTdFile {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("CtpTdFile")
            .field("front", &self.front)
            .field("md_front", &self.md_front)
            .field("td_front", &self.td_front)
            .field("broker_id", &self.broker_id)
            .field("user_id", &self.user_id)
            .field("password", &redacted_secret(&self.password))
            .field("auth_code", &redacted_secret(&self.auth_code))
            .field("app_id", &self.app_id)
            .field("flow_path", &self.flow_path)
            .field("order_interval_ms", &self.order_interval_ms)
            .field("front_timeout_ms", &self.front_timeout_ms)
            .finish()
    }
}

fn default_order_interval_ms() -> u64 {
    100
}
fn default_front_timeout_ms() -> u64 {
    30_000
}

#[derive(Debug, Deserialize, Default)]
struct RuntimeFile {
    #[serde(default)]
    threads: Option<usize>,
}

#[derive(Debug, Clone)]
pub struct GatewayIpcConfig {
    pub name: String,
    pub transport: Transport,
    pub encoding: FrameEncoding,
    pub handshake_timeout: Duration,
    pub heartbeat_interval: Duration,
    pub heartbeat_timeout: Duration,
    pub tls: Option<TlsOptions>,
}

#[allow(dead_code)]
#[derive(Debug, Clone)]
pub enum MdRuntimeConfig {
    None,
    Mock(MockMdFile),
    Tq(TqMdFile),
    Ctp(CtpTdFile),
}

#[allow(dead_code)]
#[derive(Debug, Clone)]
pub enum TdRuntimeConfig {
    None,
    Sim(SimTdFile),
    Tq(TqTdFile),
    Ctp(CtpTdFile),
}

#[derive(Debug, Clone)]
pub struct LoadedGatewayConfig {
    pub ipc: GatewayIpcConfig,
    pub md: MdRuntimeConfig,
    pub td: TdRuntimeConfig,
    pub threads: usize,
    pub source: PathBuf,
    pub gateway_id: String,
    pub required_controller_id: String,
}

pub fn load(path: impl AsRef<Path>) -> Result<LoadedGatewayConfig, ConfigError> {
    let mut path = path.as_ref().to_path_buf();
    if path.is_dir() {
        path = path.join("gw.toml");
    }
    tracing::debug!(path = %path.display(), "loading gateway configuration");
    let root = load_document(&path)?;
    let file: GatewayFile = root
        .try_into()
        .map_err(|error| ConfigError::Invalid(format!("invalid gateway config: {error}")))?;

    let ipc_key = if file.gateway.ipc.is_empty() {
        file.ipc
            .keys()
            .next()
            .cloned()
            .ok_or_else(|| ConfigError::Invalid("no [ipc.*] group configured".to_string()))?
    } else {
        file.gateway.ipc.clone()
    };
    let ipc = file
        .ipc
        .get(&ipc_key)
        .ok_or_else(|| ConfigError::Invalid(format!("ipc group '{ipc_key}' not found")))?;
    let transport_kind = ipc.transport.unwrap_or_else(|| {
        if ipc.tcp_port.unwrap_or(0) > 0 {
            TransportKind::Tcp
        } else {
            TransportKind::Uds
        }
    });
    let transport = match transport_kind {
        TransportKind::Tcp => Transport::Tcp {
            host: ipc
                .tcp_host
                .clone()
                .unwrap_or_else(|| "0.0.0.0".to_string()),
            port: ipc
                .tcp_port
                .ok_or_else(|| ConfigError::Invalid("tcp_port is required".to_string()))?,
        },
        TransportKind::Uds => Transport::Uds {
            socket: PathBuf::from(
                ipc.socket
                    .clone()
                    .ok_or_else(|| ConfigError::Invalid("socket is required".to_string()))?,
            ),
        },
    };
    let encoding = match ipc.encoding {
        EncodingKind::Json => FrameEncoding::Json,
        EncodingKind::Msgpack => FrameEncoding::MessagePack,
    };

    let md = match file.md.kind.unwrap_or(MdKind::None) {
        MdKind::None => MdRuntimeConfig::None,
        MdKind::Mock => MdRuntimeConfig::Mock(file.md.mock.unwrap_or_default()),
        MdKind::Tq => MdRuntimeConfig::Tq(file.md.tq.unwrap_or_default()),
        MdKind::Ctp => MdRuntimeConfig::Ctp(build_ctp_runtime(file.td.ctp.as_ref(), &ipc_key)),
        other => {
            return Err(ConfigError::Invalid(format!(
                "md.kind={other:?} is not supported by Rust gateway yet"
            )));
        }
    };
    let td = match file.td.kind.unwrap_or(TdKind::None) {
        TdKind::None => TdRuntimeConfig::None,
        TdKind::Sim => TdRuntimeConfig::Sim(file.td.sim.unwrap_or_default()),
        TdKind::Tq => TdRuntimeConfig::Tq(file.td.tq.unwrap_or_default()),
        TdKind::Ctp => TdRuntimeConfig::Ctp(build_ctp_runtime(file.td.ctp.as_ref(), &ipc_key)),
        other => {
            return Err(ConfigError::Invalid(format!(
                "td.kind={other:?} is not supported by Rust gateway yet"
            )));
        }
    };

    fn build_ctp_runtime(source: Option<&CtpTdFile>, ipc_key: &str) -> CtpTdFile {
        let mut ctp = source.cloned().unwrap_or_default();
        if ctp.flow_path.is_empty() {
            let account = if ctp.user_id.is_empty() {
                ipc_key
            } else {
                &ctp.user_id
            };
            ctp.flow_path = format!(
                "/tmp/tqsdk_ctp_{}_{}",
                sanitize_path(ipc_key),
                sanitize_path(account)
            );
        }
        ctp
    }

    fn sanitize_path(value: &str) -> String {
        let cleaned: String = value
            .chars()
            .map(|ch| {
                if ch.is_ascii_alphanumeric() || ch == '-' || ch == '_' {
                    ch
                } else {
                    '_'
                }
            })
            .collect();
        if cleaned.is_empty() {
            "default".to_string()
        } else {
            cleaned
        }
    }

    let tls = match ipc.tls.as_ref() {
        Some(tls) if tls.enabled => {
            let cert_file = if tls.gateway_cert_file.is_empty() {
                &tls.cert_file
            } else {
                &tls.gateway_cert_file
            };
            let key_file = if tls.gateway_key_file.is_empty() {
                &tls.key_file
            } else {
                &tls.gateway_key_file
            };
            if tls.ca_file.is_empty() || cert_file.is_empty() || key_file.is_empty() {
                return Err(ConfigError::Invalid(
                    "ipc.tls requires ca_file and gateway cert/key".to_string(),
                ));
            }
            Some(TlsOptions {
                ca_file: PathBuf::from(&tls.ca_file),
                cert_file: PathBuf::from(cert_file),
                key_file: PathBuf::from(key_file),
                server_name: tls.server_name.clone(),
                verify_peer: tls.verify_peer,
                require_client_cert: tls.require_client_cert,
            })
        }
        _ => None,
    };

    if let MdRuntimeConfig::Ctp(ctp) = &md
        && (ctp.md_front.is_empty() || ctp.td_front.is_empty())
    {
        return Err(ConfigError::Invalid(
            "md.kind=ctp requires non-empty [td.ctp].md_front and td_front".to_string(),
        ));
    }
    if let TdRuntimeConfig::Ctp(ctp) = &td
        && (ctp.md_front.is_empty() || ctp.td_front.is_empty())
    {
        return Err(ConfigError::Invalid(
            "td.kind=ctp requires non-empty [td.ctp].md_front and td_front".to_string(),
        ));
    }

    Ok(LoadedGatewayConfig {
        ipc: GatewayIpcConfig {
            name: ipc.name.clone().unwrap_or_else(|| format!("gw-{ipc_key}")),
            transport,
            encoding,
            handshake_timeout: Duration::from_millis(ipc.handshake_timeout_ms.unwrap_or(5000)),
            heartbeat_interval: Duration::from_millis(ipc.heartbeat_interval_ms.unwrap_or(5000)),
            heartbeat_timeout: Duration::from_millis(ipc.heartbeat_timeout_ms.unwrap_or(15000)),
            tls,
        },
        md,
        td,
        threads: file.runtime.threads.unwrap_or(1).max(1),
        source: path,
        gateway_id: if file.gateway.id.is_empty() {
            ipc.name.clone().unwrap_or_else(|| "tqsdk-gw".to_string())
        } else {
            file.gateway.id.clone()
        },
        required_controller_id: file.gateway.controller_id.clone(),
    })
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
            let files = include
                .get("files")
                .and_then(toml::Value::as_array)
                .ok_or_else(|| {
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

impl LoadedGatewayConfig {
    pub fn summary(&self) -> String {
        format!(
            "source={} ipc={} transport={:?} md={} td={}",
            self.source.display(),
            self.ipc.name,
            self.ipc.transport,
            match self.md {
                MdRuntimeConfig::None => "none",
                MdRuntimeConfig::Mock(_) => "mock",
                MdRuntimeConfig::Tq(_) => "tq",
                MdRuntimeConfig::Ctp(_) => "ctp",
            },
            match self.td {
                TdRuntimeConfig::None => "none",
                TdRuntimeConfig::Sim(_) => "sim",
                TdRuntimeConfig::Tq(_) => "tq",
                TdRuntimeConfig::Ctp(_) => "ctp",
            }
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
            "tqsdk-gateway-config-{}-{stamp}-{name}",
            std::process::id()
        ));
        std::fs::create_dir_all(&path).expect("temp dir");
        path
    }

    #[test]
    fn loads_mock_sim_with_included_runtime_section() {
        let dir = temp_dir("mock-sim");
        std::fs::write(dir.join("runtime.toml"), "[runtime]\nthreads = 3\n")
            .expect("runtime include");
        std::fs::write(
            dir.join("gw.toml"),
            r#"
include = { files = ["runtime.toml"] }
[gateway]
ipc = "gw-a"
[ipc.gw-a]
name = "gw-a"
transport = "tcp"
tcp_host = "127.0.0.1"
tcp_port = 4321
encoding = "msgpack"
[md]
kind = "mock"
[md.mock]
symbol = "SHFE.rb2701"
price = 3800.0
interval_ms = 200
volume = 42
[td]
kind = "sim"
[td.sim]
initial_balance = 1000000.0
[td.sim.specs."SHFE.rb2701"]
volume_multiple = 10.0
price_tick = 1.0
margin_rate = 0.1
[td.sim.last_prices]
"SHFE.rb2701" = 3800.0
"#,
        )
        .expect("main config");
        let loaded = load(&dir).expect("load");
        assert_eq!(loaded.threads, 3);
        assert!(matches!(loaded.md, MdRuntimeConfig::Mock(_)));
        assert!(matches!(loaded.td, TdRuntimeConfig::Sim(_)));
        assert!(matches!(
            loaded.ipc.transport,
            Transport::Tcp { ref host, port } if host == "127.0.0.1" && port == 4321
        ));
        std::fs::remove_dir_all(dir).ok();
    }

    #[test]
    fn debug_output_redacts_trading_credentials() {
        let ctp = CtpTdFile {
            broker_id: "9999".into(),
            user_id: "user".into(),
            password: "ctp-secret-password".into(),
            auth_code: "ctp-secret-auth".into(),
            ..CtpTdFile::default()
        };
        let text = format!("{ctp:?}");
        assert!(text.contains("CtpTdFile"));
        assert!(text.contains("<redacted>"));
        assert!(!text.contains("ctp-secret-password"));
        assert!(!text.contains("ctp-secret-auth"));

        let tq = TqTdFile {
            account_id: "acct".into(),
            password: "tq-secret-password".into(),
            ..TqTdFile::default()
        };
        let text = format!("{tq:?}");
        assert!(text.contains("TqTdFile"));
        assert!(text.contains("<redacted>"));
        assert!(!text.contains("tq-secret-password"));
    }

    #[test]
    fn rejects_unknown_md_kind_via_serde() {
        let dir = temp_dir("unknown-md");
        let path = dir.join("gw.toml");
        std::fs::write(
            &path,
            r#"
[ipc.gw-a]
transport = "tcp"
tcp_host = "127.0.0.1"
tcp_port = 4321
[md]
kind = "telepathy"
"#,
        )
        .expect("config");
        assert!(load(&path).is_err());
        std::fs::remove_dir_all(dir).ok();
    }
}
