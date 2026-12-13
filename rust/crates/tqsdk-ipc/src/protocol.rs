use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};
use serde_json::Value;

use crate::error::Result;
use crate::frame::Frame;

pub const PROTOCOL_VERSION: u32 = 1;
pub const ROLE_GATEWAY: &str = "Gateway";
pub const ROLE_NODE: &str = "Node";

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct HelloBody {
    pub version: u32,
    pub role: String,
    pub name: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct HelloAckBody {
    pub ok: bool,
    #[serde(default)]
    pub error: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct KlineSub {
    pub symbol: String,
    pub duration_ns: i64,
    pub view_width: i32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SubscribeBody {
    #[serde(default)]
    pub symbols: Vec<String>,
    #[serde(default)]
    pub klines: Vec<KlineSub>,
    #[serde(default)]
    pub release: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SubscribeAckBody {
    pub ok: bool,
    #[serde(default)]
    pub error: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct StreamMeta {
    #[serde(default)]
    pub epoch: String,
    #[serde(default)]
    pub seq: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ResumeBody {
    pub epoch: String,
    pub md_next_seq: u64,
    pub td_next_seq: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ResumeAckBody {
    #[serde(default)]
    pub epoch: String,
    #[serde(default)]
    pub md_replay: bool,
    #[serde(default)]
    pub td_replay: bool,
    #[serde(default)]
    pub md_from_seq: u64,
    #[serde(default)]
    pub td_from_seq: u64,
    #[serde(default)]
    pub td_snapshot_required: bool,
    #[serde(default)]
    pub error: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct HeartbeatBody {}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct GatewayEventBody {
    pub kind: String,
    #[serde(default)]
    pub text: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ServiceRequest {
    pub rid: u64,
    pub service: String,
    pub method: String,
    #[serde(default)]
    pub params: Value,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ServiceResponse {
    pub rid: u64,
    pub ok: bool,
    #[serde(default)]
    pub result: Value,
    #[serde(default)]
    pub error: String,
}

pub fn decode_body<T: DeserializeOwned>(frame: &Frame) -> Result<T> {
    let value = frame.decode_json()?;
    serde_json::from_value(value).map_err(Into::into)
}

pub fn decode_value(frame: &Frame) -> Result<Value> {
    frame.decode_json()
}
