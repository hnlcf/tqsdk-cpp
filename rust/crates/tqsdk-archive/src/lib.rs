use std::fmt;
use std::path::{Path, PathBuf};

use serde::Deserialize;
use thiserror::Error;

pub mod db;
pub mod history;
pub mod http;
pub mod jobs;
pub mod tick_service;

#[derive(Debug, Error)]
pub enum Error {
    #[error("io: {0}")]
    Io(#[from] std::io::Error),
    #[error("toml: {0}")]
    Toml(#[from] toml::de::Error),
    #[error("http: {0}")]
    Http(String),
    #[error("config: {0}")]
    Config(String),
}

#[derive(Debug, Clone, Deserialize, Default)]
pub struct ArchiveFile {
    #[serde(default)]
    pub archive: ArchiveSection,
}

#[derive(Clone, Deserialize)]
pub struct ArchiveSection {
    #[serde(default = "default_bind")]
    pub bind: String,
    #[serde(default = "default_port")]
    pub port: u16,
    #[serde(default)]
    pub token: String,
    #[serde(default)]
    pub db: PathBuf,
    #[serde(default)]
    pub symbols_file: PathBuf,
    #[serde(default)]
    pub ticks_dir: PathBuf,
    #[serde(default = "default_jobs_file")]
    pub jobs_file: PathBuf,
    #[serde(default = "default_backup_dir")]
    pub backup_dir: PathBuf,
    #[serde(default = "default_backup_keep")]
    pub backup_keep: usize,
    #[serde(default = "default_page_limit")]
    pub page_limit: usize,
    #[serde(default = "default_memory_limit")]
    pub memory_limit: String,
    #[serde(default = "default_temp_directory")]
    pub temp_directory: PathBuf,
    #[serde(default = "default_max_temp")]
    pub max_temp_directory_size: String,
    #[serde(default)]
    pub control: ControlSection,
    #[serde(default)]
    pub http: HttpSection,
    #[serde(default)]
    pub tq: TqSection,
    #[serde(default)]
    pub universe: UniverseSection,
    #[serde(default)]
    pub tick: TickSection,
}

#[derive(Debug, Clone, Deserialize, Default)]
pub struct UniverseSection {
    #[serde(default)]
    pub symbols: Vec<String>,
    #[serde(default)]
    pub all: bool,
    #[serde(default)]
    pub priority: bool,
}

#[derive(Clone, Deserialize)]
pub struct TickSection {
    #[serde(default)]
    pub enabled: bool,
    #[serde(default = "default_batch_size")]
    pub batch_size: usize,
    #[serde(default = "default_flush_interval_ms")]
    pub flush_interval_ms: u64,
    /// Upstream tick source: "tq" (own TQ WebSocket, default) or "node"
    /// (consume the node's shared market-data WebSocket stream).
    #[serde(default = "default_tick_source")]
    pub source: String,
    #[serde(default = "default_node_ws_url")]
    pub node_url: String,
    #[serde(default = "default_node_account")]
    pub node_account: String,
    #[serde(default)]
    pub node_token: String,
}

impl fmt::Debug for TickSection {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("TickSection")
            .field("enabled", &self.enabled)
            .field("batch_size", &self.batch_size)
            .field("flush_interval_ms", &self.flush_interval_ms)
            .field("source", &self.source)
            .field("node_url", &self.node_url)
            .field("node_account", &self.node_account)
            .field("node_token", &redacted_secret(&self.node_token))
            .finish()
    }
}

fn default_batch_size() -> usize {
    2000
}
fn default_flush_interval_ms() -> u64 {
    5000
}
fn default_tick_source() -> String {
    "tq".to_string()
}
fn default_node_ws_url() -> String {
    "ws://127.0.0.1:18081/stream".to_string()
}
fn default_node_account() -> String {
    "default".to_string()
}

impl Default for TickSection {
    fn default() -> Self {
        Self {
            enabled: false,
            batch_size: default_batch_size(),
            flush_interval_ms: default_flush_interval_ms(),
            source: default_tick_source(),
            node_url: default_node_ws_url(),
            node_account: default_node_account(),
            node_token: String::new(),
        }
    }
}

#[derive(Clone, Deserialize)]
pub struct TqSection {
    #[serde(default = "default_tq_host")]
    pub host: String,
    #[serde(default = "default_tq_port")]
    pub port: String,
    #[serde(default = "default_tq_path")]
    pub path: String,
    #[serde(default)]
    pub proxy: String,
    #[serde(default)]
    pub backfill_proxies: String,
}

struct RedactedProxy<'a>(&'a str);

impl fmt::Debug for RedactedProxy<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        if self.0.is_empty() {
            f.write_str("\"\"")
        } else if self.0.contains('@') {
            f.write_str("\"<redacted>\"")
        } else {
            fmt::Debug::fmt(self.0, f)
        }
    }
}

impl fmt::Debug for TqSection {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("TqSection")
            .field("host", &self.host)
            .field("port", &self.port)
            .field("path", &self.path)
            .field("proxy", &RedactedProxy(&self.proxy))
            .field("backfill_proxies", &RedactedProxy(&self.backfill_proxies))
            .finish()
    }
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

impl Default for TqSection {
    fn default() -> Self {
        Self {
            host: default_tq_host(),
            port: default_tq_port(),
            path: default_tq_path(),
            proxy: String::new(),
            backfill_proxies: String::new(),
        }
    }
}

#[derive(Debug, Clone, Deserialize, Default)]
pub struct HttpTlsSection {
    #[serde(default)]
    pub enabled: bool,
    #[serde(default)]
    pub ca_file: String,
    #[serde(default)]
    pub cert_file: String,
    #[serde(default)]
    pub key_file: String,
    #[serde(default)]
    pub server_name: String,
    #[serde(default = "default_true")]
    pub verify_peer: bool,
    #[serde(default = "default_true")]
    pub require_client_cert: bool,
}

fn default_true() -> bool {
    true
}

#[derive(Clone, Deserialize)]
pub struct HttpSection {
    #[serde(default = "default_bind")]
    pub bind: String,
    #[serde(default = "default_port")]
    pub port: u16,
    #[serde(default)]
    pub token: String,
    #[serde(default)]
    pub tls: Option<HttpTlsSection>,
}

fn redacted_secret(value: &str) -> &'static str {
    if value.is_empty() { "" } else { "<redacted>" }
}

impl fmt::Debug for HttpSection {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("HttpSection")
            .field("bind", &self.bind)
            .field("port", &self.port)
            .field("token", &redacted_secret(&self.token))
            .field(
                "tls",
                &self.tls.as_ref().map(|tls| {
                    if tls.enabled {
                        "<enabled>"
                    } else {
                        "<disabled>"
                    }
                }),
            )
            .finish()
    }
}

impl Default for HttpSection {
    fn default() -> Self {
        Self {
            bind: default_bind(),
            port: default_port(),
            token: String::new(),
            tls: None,
        }
    }
}

#[derive(Debug, Clone, Deserialize)]
pub struct ControlSection {
    #[serde(default = "default_pid_file")]
    pub pid_file: PathBuf,
    #[serde(default)]
    pub socket: PathBuf,
}

fn default_bind() -> String {
    "127.0.0.1".to_string()
}
fn default_port() -> u16 {
    18093
}
fn default_pid_file() -> PathBuf {
    PathBuf::from("run/archived.pid")
}
fn default_jobs_file() -> PathBuf {
    PathBuf::from("run/jobs.json")
}
fn default_backup_dir() -> PathBuf {
    PathBuf::from("archive/backups")
}
fn default_backup_keep() -> usize {
    7
}
fn default_page_limit() -> usize {
    1000
}
fn default_memory_limit() -> String {
    "4GB".to_string()
}
fn default_temp_directory() -> PathBuf {
    PathBuf::from("run/archived-tmp")
}
fn default_max_temp() -> String {
    "20GB".to_string()
}

impl Default for ArchiveSection {
    fn default() -> Self {
        Self {
            bind: default_bind(),
            port: default_port(),
            token: String::new(),
            db: PathBuf::new(),
            symbols_file: PathBuf::new(),
            ticks_dir: PathBuf::new(),
            jobs_file: default_jobs_file(),
            backup_dir: default_backup_dir(),
            backup_keep: default_backup_keep(),
            page_limit: default_page_limit(),
            memory_limit: default_memory_limit(),
            temp_directory: default_temp_directory(),
            max_temp_directory_size: default_max_temp(),
            control: ControlSection::default(),
            http: HttpSection::default(),
            tq: TqSection::default(),
            universe: UniverseSection::default(),
            tick: TickSection::default(),
        }
    }
}

impl fmt::Debug for ArchiveSection {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("ArchiveSection")
            .field("bind", &self.bind)
            .field("port", &self.port)
            .field("token", &redacted_secret(&self.token))
            .field("db", &self.db)
            .field("symbols_file", &self.symbols_file)
            .field("ticks_dir", &self.ticks_dir)
            .field("jobs_file", &self.jobs_file)
            .field("backup_dir", &self.backup_dir)
            .field("backup_keep", &self.backup_keep)
            .field("page_limit", &self.page_limit)
            .field("memory_limit", &self.memory_limit)
            .field("temp_directory", &self.temp_directory)
            .field("max_temp_directory_size", &self.max_temp_directory_size)
            .field("control", &self.control)
            .field("http", &self.http)
            .field("tq", &self.tq)
            .field("universe", &self.universe)
            .field("tick", &self.tick)
            .finish()
    }
}

impl Default for ControlSection {
    fn default() -> Self {
        Self {
            pid_file: default_pid_file(),
            socket: PathBuf::new(),
        }
    }
}

pub fn load(path: impl AsRef<Path>) -> Result<ArchiveFile, Error> {
    let text = std::fs::read_to_string(path)?;
    let config: ArchiveFile = toml::from_str(&text)?;
    config.validate().map_err(Error::Config)?;
    Ok(config)
}

impl ArchiveFile {
    pub fn validate(&self) -> Result<(), String> {
        let archive = &self.archive;
        let bind = if archive.http.bind.is_empty() {
            &archive.bind
        } else {
            &archive.http.bind
        };
        if bind.trim().is_empty() {
            return Err("archive bind must not be empty".to_string());
        }
        if archive.http.port == 0 || archive.port == 0 {
            return Err("archive http port must be non-zero".to_string());
        }
        if archive.page_limit == 0 || archive.page_limit > 100_000 {
            return Err("archive.page_limit must be in 1..=100000".to_string());
        }
        if archive.tick.batch_size == 0 {
            return Err("archive.tick.batch_size must be positive".to_string());
        }
        if archive.tick.flush_interval_ms == 0 {
            return Err("archive.tick.flush_interval_ms must be positive".to_string());
        }
        let tick_source = archive.tick.source.trim().to_ascii_lowercase();
        if tick_source != "tq" && tick_source != "node" {
            return Err("archive.tick.source must be 'tq' or 'node'".to_string());
        }
        if tick_source == "node" && archive.tick.node_url.trim().is_empty() {
            return Err("archive.tick.node_url is required when tick.source = 'node'".to_string());
        }
        if archive.memory_limit.trim().is_empty()
            || archive.max_temp_directory_size.trim().is_empty()
        {
            return Err("archive memory/temp limits must not be empty".to_string());
        }
        if archive.temp_directory.as_os_str().is_empty() {
            return Err("archive.temp_directory must not be empty".to_string());
        }
        if archive.backup_dir.as_os_str().is_empty() {
            return Err("archive.backup_dir must not be empty".to_string());
        }
        if archive.tq.host.trim().is_empty()
            || archive.tq.path.trim().is_empty()
            || archive.tq.port.trim().is_empty()
        {
            return Err("archive.tq host/port/path must not be empty".to_string());
        }
        archive
            .tq
            .port
            .parse::<u16>()
            .map_err(|_| "archive.tq.port must be a valid UDP/TCP port".to_string())?;
        if let Some(tls) = &archive.http.tls
            && tls.enabled
        {
            if tls.cert_file.is_empty() || tls.key_file.is_empty() {
                return Err("archive.http.tls requires cert_file and key_file".to_string());
            }
            if tls.require_client_cert && tls.ca_file.is_empty() {
                return Err("archive.http.tls.require_client_cert requires ca_file".to_string());
            }
        }
        Ok(())
    }

    pub fn validate_for_daemon(&self) -> Result<(), String> {
        self.validate()?;
        let archive = &self.archive;
        if archive.db.as_os_str().is_empty() {
            return Err("archive.db is required for the archive daemon".to_string());
        }
        if archive.tick.enabled && archive.ticks_dir.as_os_str().is_empty() {
            return Err(
                "archive.ticks_dir is required when tick collection is enabled".to_string(),
            );
        }
        let bind = if archive.http.bind.is_empty() {
            &archive.bind
        } else {
            &archive.http.bind
        };
        let loopback = matches!(bind.as_str(), "127.0.0.1" | "localhost" | "::1");
        let token = if archive.http.token.is_empty() {
            &archive.token
        } else {
            &archive.http.token
        };
        if !loopback && token.is_empty() {
            return Err(
                "non-loopback archive HTTP bind requires archive.http.token or archive.token"
                    .to_string(),
            );
        }
        if !loopback && !archive.http.tls.as_ref().is_some_and(|tls| tls.enabled) {
            return Err(
                "non-loopback archive HTTP bind requires archive.http.tls.enabled = true"
                    .to_string(),
            );
        }
        Ok(())
    }

    pub fn base_url(&self) -> String {
        let bind = if self.archive.http.bind.is_empty() {
            &self.archive.bind
        } else {
            &self.archive.http.bind
        };
        let port = if self.archive.http.port == default_port() {
            self.archive.port
        } else {
            self.archive.http.port
        };
        let host = if bind.is_empty() || bind == "0.0.0.0" {
            "127.0.0.1"
        } else {
            bind
        };
        let scheme = if self
            .archive
            .http
            .tls
            .as_ref()
            .is_some_and(|tls| tls.enabled)
        {
            "https"
        } else {
            "http"
        };
        format!("{scheme}://{host}:{port}")
    }
}

pub struct Client {
    base: String,
    token: String,
    agent: ureq::Agent,
}

impl Client {
    pub fn new(config: &ArchiveFile) -> Self {
        let mut builder = ureq::AgentBuilder::new()
            .timeout_connect(std::time::Duration::from_secs(5))
            .timeout_read(std::time::Duration::from_secs(30))
            .timeout_write(std::time::Duration::from_secs(10));
        if let Some(tls) = config.archive.http.tls.as_ref()
            && tls.enabled
        {
            match crate::http::tls_options(tls)
                .and_then(|options| options.client_config().map_err(|error| error.to_string()))
            {
                Ok(tls_config) => {
                    builder = builder.tls_config(std::sync::Arc::new(tls_config));
                }
                Err(error) => {
                    tracing::warn!(%error, "archive CLI TLS config invalid; using defaults");
                }
            }
        }
        Self {
            base: config.base_url(),
            token: if config.archive.http.token.is_empty() {
                config.archive.token.clone()
            } else {
                config.archive.http.token.clone()
            },
            agent: builder.build(),
        }
    }

    pub fn request(
        &self,
        method: &str,
        target: &str,
        body: Option<&str>,
    ) -> Result<(u16, String), Error> {
        let url = format!("{}{}", self.base, target);
        let request = match method {
            "GET" => self.agent.get(&url),
            "POST" => self.agent.post(&url),
            other => return Err(Error::Http(format!("unsupported method {other}"))),
        };
        let request = if self.token.is_empty() {
            request
        } else {
            request.set("Authorization", &format!("Bearer {}", self.token))
        };
        let result = match body {
            Some(body) => request
                .set("Content-Type", "application/json")
                .send_string(body),
            None => request.call(),
        };
        match result {
            Ok(response) => {
                let status = response.status();
                let text = response
                    .into_string()
                    .map_err(|error| Error::Http(error.to_string()))?;
                Ok((status, text))
            }
            Err(ureq::Error::Status(status, response)) => {
                let text = response.into_string().unwrap_or_default();
                Ok((status, text))
            }
            Err(error) => Err(Error::Http(error.to_string())),
        }
    }

    pub fn print(&self, method: &str, target: &str, body: Option<&str>) -> Result<(), Error> {
        let (status, text) = self.request(method, target, body)?;
        println!("{text}");
        if (200..300).contains(&status) {
            Ok(())
        } else {
            Err(Error::Http(format!("archive HTTP {status}")))
        }
    }

    pub fn health(&self) -> bool {
        self.request("GET", "/healthz", None)
            .map(|(status, _)| status == 200)
            .unwrap_or(false)
    }
}

pub const PERIODS: &[(&str, i64, bool)] = &[
    ("1m", 60_000_000_000, true),
    ("5m", 300_000_000_000, true),
    ("10m", 600_000_000_000, false),
    ("15m", 900_000_000_000, true),
    ("30m", 1_800_000_000_000, true),
    ("1h", 3_600_000_000_000, true),
    ("2h", 7_200_000_000_000, true),
    ("4h", 14_400_000_000_000, true),
    ("1d", 86_400_000_000_000, true),
    ("3d", 259_200_000_000_000, true),
    ("1w", 604_800_000_000_000, true),
    ("2w", 1_209_600_000_000_000, true),
    ("1M", 2_592_000_000_000_000, false),
    ("3M", 7_776_000_000_000_000, false),
    ("12M", 31_104_000_000_000_000, false),
];

pub fn period_duration(period: &str) -> i64 {
    PERIODS
        .iter()
        .find(|(id, _, _)| *id == period)
        .map_or(0, |(_, duration, _)| *duration)
}

/// Aggregate source bars into a derived archive period.
pub fn derive_bars(
    target_duration_ns: i64,
    source: &[serde_json::Value],
) -> Vec<serde_json::Value> {
    if !matches!(
        target_duration_ns,
        600_000_000_000 | 2_592_000_000_000_000 | 7_776_000_000_000_000 | 31_104_000_000_000_000
    ) {
        return Vec::new();
    }
    let mut bars = source.to_vec();
    bars.sort_by_key(|bar| {
        bar.get("datetime")
            .and_then(serde_json::Value::as_i64)
            .unwrap_or(0)
    });
    let mut out = Vec::new();
    let mut index = 0;
    while index < bars.len() {
        let key = group_key(target_duration_ns, &bars[index]);
        let start = index;
        while index < bars.len() && group_key(target_duration_ns, &bars[index]) == key {
            index += 1;
        }
        let group = &bars[start..index];
        let mut bar = group[0].clone();
        bar["datetime"] = group[0]["datetime"].clone();
        let first_open = group[0]
            .get("open")
            .cloned()
            .unwrap_or(serde_json::Value::Null);
        let mut high = group[0]
            .get("high")
            .and_then(serde_json::Value::as_f64)
            .unwrap_or(0.0);
        let mut low = group[0]
            .get("low")
            .and_then(serde_json::Value::as_f64)
            .unwrap_or(0.0);
        let mut volume = 0u64;
        for item in group {
            high = high.max(
                item.get("high")
                    .and_then(serde_json::Value::as_f64)
                    .unwrap_or(high),
            );
            low = low.min(
                item.get("low")
                    .and_then(serde_json::Value::as_f64)
                    .unwrap_or(low),
            );
            volume += item
                .get("volume")
                .and_then(serde_json::Value::as_u64)
                .unwrap_or(0);
        }
        bar["open"] = first_open;
        bar["high"] = serde_json::json!(high);
        bar["low"] = serde_json::json!(low);
        bar["close"] = group
            .last()
            .and_then(|item| item.get("close"))
            .cloned()
            .unwrap_or(serde_json::Value::Null);
        bar["volume"] = serde_json::json!(volume);
        bar["open_oi"] = group[0]
            .get("open_oi")
            .cloned()
            .unwrap_or(serde_json::json!(0));
        bar["close_oi"] = group
            .last()
            .and_then(|item| item.get("close_oi"))
            .cloned()
            .unwrap_or(serde_json::json!(0));
        out.push(bar);
    }
    out
}

fn group_key(target_duration_ns: i64, bar: &serde_json::Value) -> i64 {
    let datetime = bar
        .get("datetime")
        .and_then(serde_json::Value::as_i64)
        .unwrap_or(0);
    if target_duration_ns == 2_592_000_000_000_000
        || target_duration_ns == 7_776_000_000_000_000
        || target_duration_ns == 31_104_000_000_000_000
    {
        let seconds = (datetime + 8 * 60 * 60 * 1_000_000_000) / 1_000_000_000;
        let days = seconds.div_euclid(86_400);
        // Convert days since Unix epoch to a stable year-month key.
        let z = days + 719_468;
        let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
        let doe = z - era * 146_097;
        let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
        let y = yoe + era * 400;
        let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
        let mp = (5 * doy + 2) / 153;
        let month = if mp < 10 { mp + 3 } else { mp - 9 };
        let year = if month <= 2 { y + 1 } else { y };
        let ym = year * 12 + month;
        if target_duration_ns == 2_592_000_000_000_000 {
            ym
        } else if target_duration_ns == 7_776_000_000_000_000 {
            ym / 3
        } else {
            ym / 12
        }
    } else {
        datetime / target_duration_ns
    }
}

pub fn resolve_universe(config: &ArchiveSection) -> Result<Vec<String>, String> {
    if !config.universe.symbols.is_empty() {
        return Ok(config.universe.symbols.clone());
    }
    if !config.universe.all && !config.universe.priority {
        return Ok(Vec::new());
    }
    let configured = if config.symbols_file.as_os_str().is_empty() {
        PathBuf::from("symbol.json")
    } else {
        config.symbols_file.clone()
    };
    let candidates = [configured.clone(), PathBuf::from("run/symbol.json")];
    let mut chosen = None;
    let mut last_error = String::new();
    for path in candidates {
        match std::fs::read_to_string(&path) {
            Ok(text) => match serde_json::from_str::<serde_json::Value>(&text) {
                Ok(value) => {
                    chosen = Some(value);
                    break;
                }
                Err(error) => last_error = format!("parse symbols {}: {error}", path.display()),
            },
            Err(error) => last_error = format!("read symbols {}: {error}", path.display()),
        }
    }
    let value = chosen.ok_or_else(|| {
        if last_error.is_empty() {
            "symbol.json is not available; start the node catalog downloader first".to_string()
        } else {
            last_error
        }
    })?;
    let Some(object) = value.as_object() else {
        return Err("symbol.json must be an object".to_string());
    };
    let mut symbols = Vec::new();
    for (symbol, info) in object {
        let class = info.get("class").and_then(serde_json::Value::as_str);
        let include = match class {
            Some("FUTURE") => config.universe.all,
            Some("FUTURE_CONT") | Some("FUTURE_INDEX") => {
                config.universe.all || config.universe.priority
            }
            _ => false,
        };
        if include && info.get("expired").and_then(serde_json::Value::as_bool) != Some(true) {
            symbols.push(symbol.clone());
        }
    }
    symbols.sort();
    Ok(symbols)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn period_lookup_matches_cpp_catalog() {
        assert_eq!(period_duration("1m"), 60_000_000_000);
        assert_eq!(period_duration("12M"), 31_104_000_000_000_000);
        assert_eq!(period_duration("unknown"), 0);
    }

    #[test]
    fn default_endpoint_uses_localhost() {
        let file = ArchiveFile::default();
        assert_eq!(file.base_url(), "http://127.0.0.1:18093");
    }

    #[test]
    fn tq_section_parses_auto_and_backfill_proxies() {
        let tq: TqSection = toml::from_str(
            r#"
            proxy = "http://127.0.0.1:10810"
            backfill_proxies = "http://127.0.0.1:10901, socks5://127.0.0.1:10902"
            "#,
        )
        .expect("tq config");
        assert_eq!(tq.proxy, "http://127.0.0.1:10810");
        assert_eq!(
            tq.backfill_proxies,
            "http://127.0.0.1:10901, socks5://127.0.0.1:10902"
        );

        let defaults = TqSection::default();
        assert!(defaults.proxy.is_empty());
        assert!(defaults.backfill_proxies.is_empty());
    }

    #[test]
    fn archive_config_debug_redacts_tokens() {
        let config = ArchiveSection {
            token: "archive-top-secret".to_string(),
            http: HttpSection {
                token: "archive-http-secret".to_string(),
                ..HttpSection::default()
            },
            ..ArchiveSection::default()
        };
        let text = format!("{config:?}");
        assert!(text.contains("<redacted>"));
        assert!(!text.contains("archive-top-secret"));
        assert!(!text.contains("archive-http-secret"));
    }
}
