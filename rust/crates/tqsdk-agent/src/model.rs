use std::collections::BTreeMap;
use std::fmt;

use serde::{Deserialize, Serialize};

pub const AGENT_API_VERSION: u32 = 1;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "lowercase")]
pub enum GatewayRole {
    #[default]
    Md,
    Td,
    Both,
}

impl GatewayRole {
    pub fn includes_md(self) -> bool {
        matches!(self, Self::Md | Self::Both)
    }

    pub fn includes_td(self) -> bool {
        matches!(self, Self::Td | Self::Both)
    }

    pub fn as_str(self) -> &'static str {
        match self {
            Self::Md => "md",
            Self::Td => "td",
            Self::Both => "both",
        }
    }
}

#[derive(Default, Clone, Serialize, Deserialize, PartialEq)]
pub struct CtpSpec {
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
    #[serde(default)]
    pub order_interval_ms: Option<u64>,
    #[serde(default)]
    pub front_timeout_ms: Option<u64>,
}

impl fmt::Debug for CtpSpec {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("CtpSpec")
            .field("front", &self.front)
            .field("md_front", &self.md_front)
            .field("td_front", &self.td_front)
            .field("broker_id", &self.broker_id)
            .field("user_id", &self.user_id)
            .field("password", &redacted(&self.password))
            .field("auth_code", &redacted(&self.auth_code))
            .field("app_id", &self.app_id)
            .field("flow_path", &self.flow_path)
            .finish()
    }
}

fn redacted(value: &str) -> &'static str {
    if value.is_empty() { "" } else { "<redacted>" }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct TqMdSpec {
    #[serde(default)]
    pub host: String,
    #[serde(default)]
    pub port: String,
    #[serde(default)]
    pub path: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq)]
pub struct MockMdSpec {
    #[serde(default)]
    pub symbol: Option<String>,
    #[serde(default)]
    pub price: Option<f64>,
    #[serde(default)]
    pub interval_ms: Option<u64>,
    #[serde(default)]
    pub volume: Option<u64>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq)]
pub struct SimSpec {
    #[serde(default)]
    pub volume_multiple: Option<f64>,
    #[serde(default)]
    pub price_tick: Option<f64>,
    #[serde(default)]
    pub margin_rate: Option<f64>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq)]
pub struct SimTdSpec {
    #[serde(default)]
    pub initial_balance: Option<f64>,
    #[serde(default)]
    pub specs: BTreeMap<String, SimSpec>,
    #[serde(default)]
    pub last_prices: BTreeMap<String, f64>,
}

#[derive(Default, Clone, Serialize, Deserialize, PartialEq)]
pub struct TqTdSpec {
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

impl fmt::Debug for TqTdSpec {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("TqTdSpec")
            .field("broker_name", &self.broker_name)
            .field("account_id", &self.account_id)
            .field("password", &redacted(&self.password))
            .field("broker_id", &self.broker_id)
            .field("front_url", &self.front_url)
            .field("td_url", &self.td_url)
            .finish()
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct GatewayTlsSpec {
    #[serde(default)]
    pub enabled: Option<bool>,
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

impl GatewayTlsSpec {
    pub fn is_enabled(&self) -> bool {
        self.enabled.unwrap_or(true)
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct GatewayIpcSpec {
    /// "uds" (default) or "tcp".
    #[serde(default)]
    pub transport: Option<String>,
    #[serde(default)]
    pub socket: Option<String>,
    /// Bind host for tcp transport (default 127.0.0.1).
    #[serde(default)]
    pub tcp_host: Option<String>,
    #[serde(default)]
    pub tcp_port: Option<u16>,
    /// Host advertised to the node for tcp transport; defaults to bind host or
    /// 127.0.0.1 when binding a wildcard address.
    #[serde(default)]
    pub advertise_host: Option<String>,
    #[serde(default)]
    pub encoding: Option<String>,
    #[serde(default)]
    pub handshake_timeout_ms: Option<u64>,
    #[serde(default)]
    pub heartbeat_interval_ms: Option<u64>,
    #[serde(default)]
    pub heartbeat_timeout_ms: Option<u64>,
    #[serde(default)]
    pub tls: Option<GatewayTlsSpec>,
}

#[derive(Clone, Default, Serialize, Deserialize, PartialEq)]
pub struct ManagedGatewaySpec {
    pub id: String,
    pub role: GatewayRole,
    #[serde(default)]
    pub md_kind: Option<String>,
    #[serde(default)]
    pub td_kind: Option<String>,
    #[serde(default)]
    pub tq_md: Option<TqMdSpec>,
    #[serde(default)]
    pub mock_md: Option<MockMdSpec>,
    #[serde(default)]
    pub ctp: Option<CtpSpec>,
    #[serde(default)]
    pub sim_td: Option<SimTdSpec>,
    #[serde(default)]
    pub tq_td: Option<TqTdSpec>,
    #[serde(default)]
    pub controller_id: Option<String>,
    #[serde(default)]
    pub ipc: Option<GatewayIpcSpec>,
}

impl fmt::Debug for ManagedGatewaySpec {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("ManagedGatewaySpec")
            .field("id", &self.id)
            .field("role", &self.role)
            .field("md_kind", &self.md_kind)
            .field("td_kind", &self.td_kind)
            .field("controller_id", &self.controller_id)
            .field("ipc", &self.ipc)
            .finish_non_exhaustive()
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct GatewayEndpoint {
    /// "uds" or "tcp".
    pub transport: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub socket: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub host: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub port: Option<u16>,
    #[serde(default)]
    pub tls: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum AgentGatewayState {
    Starting,
    Running,
    Restarting,
    Stopped,
    Failed,
}

impl AgentGatewayState {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Starting => "starting",
            Self::Running => "running",
            Self::Restarting => "restarting",
            Self::Stopped => "stopped",
            Self::Failed => "failed",
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AgentGatewayStatus {
    pub id: String,
    pub state: AgentGatewayState,
    #[serde(default)]
    pub pid: Option<u32>,
    #[serde(default)]
    pub config_version: u64,
    #[serde(default)]
    pub config_hash: String,
    #[serde(default)]
    pub endpoint: Option<GatewayEndpoint>,
    #[serde(default)]
    pub message: String,
    #[serde(default)]
    pub restarts: u64,
    #[serde(default)]
    pub updated_at_ms: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AgentInfo {
    pub agent_id: String,
    pub version: String,
    pub api_version: u32,
    pub gateway_bin: String,
    pub state_dir: String,
    pub gateways: usize,
    pub uptime_ms: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DeleteGatewayResponse {
    pub ok: bool,
    pub id: String,
}
