use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};
use serde_json::Value;

use crate::error::Result;
use crate::frame::Frame;

pub const PROTOCOL_VERSION: u32 = 1;
pub const ROLE_GATEWAY: &str = "Gateway";
pub const ROLE_NODE: &str = "Node";

#[derive(Debug, Clone, Serialize, Deserialize, Default)]
pub struct HelloBody {
    pub version: u32,
    pub role: String,
    pub name: String,
    /// Stable gateway identity (configured as `[gateway].id`), used by remote
    /// nodes to verify they reached the intended adapter.
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub gateway_id: String,
    /// Identity of the controlling node (or node-owned market-data link), used
    /// by trading gateways to enforce a single-controller lease.
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub controller_id: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub md_present: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub td_present: Option<bool>,
}

#[derive(Debug, Clone, Serialize, Deserialize, Default)]
pub struct HelloAckBody {
    pub ok: bool,
    #[serde(default)]
    pub error: String,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub gateway_id: String,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub controller_id: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub md_present: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub td_present: Option<bool>,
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
    /// Set when the gateway cannot replay a contiguous market stream; the node
    /// must reset market state and re-subscribe to obtain a fresh snapshot.
    #[serde(default, skip_serializing_if = "is_false")]
    pub md_reset_required: bool,
    #[serde(default)]
    pub error: String,
}

fn is_false(value: &bool) -> bool {
    !*value
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct HeartbeatBody {}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum GatewayEventKind {
    Disconnected,
    Error,
    #[serde(other)]
    Unknown,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct GatewayEventBody {
    pub kind: GatewayEventKind,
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

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
pub enum Direction {
    #[default]
    BUY,
    SELL,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
pub enum Offset {
    #[default]
    OPEN,
    CLOSE,
    CLOSETODAY,
    CLOSEYESTERDAY,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
pub enum PriceType {
    ANY,
    #[default]
    LIMIT,
    BEST,
    FIVELEVEL,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
pub enum TimeCondition {
    IOC,
    GFS,
    #[default]
    GFD,
    GTD,
    GTC,
    GFA,
    FOK,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
pub enum VolumeCondition {
    #[default]
    ANY,
    MIN,
    ALL,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
pub enum AdvancedOrder {
    #[default]
    NONE,
    FAK,
    FOK,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct InsertOrderBody {
    pub instrument_id: String,
    #[serde(default)]
    pub exchange_id: String,
    #[serde(default)]
    pub direction: Direction,
    #[serde(default)]
    pub offset: Offset,
    #[serde(default)]
    pub price_type: PriceType,
    #[serde(default)]
    pub limit_price: Option<f64>,
    #[serde(default)]
    pub time_cond: TimeCondition,
    #[serde(default)]
    pub volume_cond: VolumeCondition,
    #[serde(default)]
    pub advanced: AdvancedOrder,
    #[serde(default)]
    pub offset_leg2: String,
    pub volume: u64,
    #[serde(default)]
    pub min_volume: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CancelOrderBody {
    pub order_id: String,
    #[serde(default)]
    pub exchange_order_id: String,
}

/// Node -> gateway command. The wire discriminator is `op`.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "op")]
pub enum CommandBody {
    InsertOrder {
        #[serde(default)]
        rid: String,
        insert: InsertOrderBody,
    },
    CancelOrder {
        #[serde(default)]
        rid: String,
        cancel: CancelOrderBody,
    },
}

impl CommandBody {
    pub fn rid(&self) -> &str {
        match self {
            Self::InsertOrder { rid, .. } | Self::CancelOrder { rid, .. } => rid,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CommandAckBody {
    pub success: bool,
    #[serde(default)]
    pub order_id: String,
    #[serde(default)]
    pub error_msg: String,
}
