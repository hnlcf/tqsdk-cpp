use std::time::Duration;

use serde::Serialize;
use serde_json::Value;
use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt};

use crate::error::{IpcError, Result};
use crate::msgpack;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(u8)]
pub enum FrameType {
    Hello = 0x01,
    HelloAck = 0x02,
    Subscribe = 0x03,
    SubscribeAck = 0x04,
    Snapshot = 0x05,
    Diff = 0x06,
    Command = 0x07,
    CommandAck = 0x08,
    GatewayEvent = 0x09,
    MarketDataPush = 0x0a,
    TradePush = 0x0b,
    QueryOrders = 0x0c,
    QueryOrdersAck = 0x0d,
    Heartbeat = 0x0e,
    HeartbeatAck = 0x0f,
    Goodbye = 0x10,
    Resume = 0x11,
    ResumeAck = 0x12,
    TradeSnapshot = 0x13,
    ServiceRequest = 0x14,
    ServiceResponse = 0x15,
}

impl TryFrom<u8> for FrameType {
    type Error = IpcError;

    fn try_from(value: u8) -> Result<Self> {
        match value {
            0x01 => Ok(Self::Hello),
            0x02 => Ok(Self::HelloAck),
            0x03 => Ok(Self::Subscribe),
            0x04 => Ok(Self::SubscribeAck),
            0x05 => Ok(Self::Snapshot),
            0x06 => Ok(Self::Diff),
            0x07 => Ok(Self::Command),
            0x08 => Ok(Self::CommandAck),
            0x09 => Ok(Self::GatewayEvent),
            0x0a => Ok(Self::MarketDataPush),
            0x0b => Ok(Self::TradePush),
            0x0c => Ok(Self::QueryOrders),
            0x0d => Ok(Self::QueryOrdersAck),
            0x0e => Ok(Self::Heartbeat),
            0x0f => Ok(Self::HeartbeatAck),
            0x10 => Ok(Self::Goodbye),
            0x11 => Ok(Self::Resume),
            0x12 => Ok(Self::ResumeAck),
            0x13 => Ok(Self::TradeSnapshot),
            0x14 => Ok(Self::ServiceRequest),
            0x15 => Ok(Self::ServiceResponse),
            other => Err(IpcError::Protocol(format!(
                "unknown frame type 0x{other:02x}"
            ))),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(u8)]
pub enum FrameEncoding {
    Json = 0x00,
    MessagePack = 0x01,
}

impl FrameEncoding {
    pub fn from_name(name: &str) -> Option<Self> {
        match name {
            "json" => Some(Self::Json),
            "msgpack" | "messagepack" => Some(Self::MessagePack),
            _ => None,
        }
    }
}

impl TryFrom<u8> for FrameEncoding {
    type Error = IpcError;

    fn try_from(value: u8) -> Result<Self> {
        match value {
            0x00 => Ok(Self::Json),
            0x01 => Ok(Self::MessagePack),
            other => Err(IpcError::Protocol(format!(
                "unknown encoding 0x{other:02x}"
            ))),
        }
    }
}

#[derive(Debug, Clone)]
pub struct Frame {
    pub frame_type: FrameType,
    pub encoding: FrameEncoding,
    pub payload: Vec<u8>,
}

impl Frame {
    pub fn decode_json(&self) -> Result<Value> {
        match self.encoding {
            FrameEncoding::Json => Ok(serde_json::from_slice(&self.payload)?),
            FrameEncoding::MessagePack => msgpack::decode(&self.payload),
        }
    }
}

pub const DEFAULT_ENCODING: FrameEncoding = FrameEncoding::MessagePack;
const MAX_FRAME_PAYLOAD: usize = 64 * 1024 * 1024;
const WRITE_TIMEOUT: Duration = Duration::from_secs(10);

pub fn encode_body<T: Serialize>(body: &T, encoding: FrameEncoding) -> Result<Vec<u8>> {
    match encoding {
        FrameEncoding::Json => Ok(serde_json::to_vec(body)?),
        FrameEncoding::MessagePack => {
            let value = serde_json::to_value(body)?;
            Ok(msgpack::encode(&value))
        }
    }
}

pub async fn write_frame<W: AsyncWrite + Unpin>(
    writer: &mut W,
    frame_type: FrameType,
    encoding: FrameEncoding,
    payload: &[u8],
) -> Result<()> {
    let length = u32::try_from(payload.len() + 2)
        .map_err(|_| IpcError::Protocol("frame too large".to_string()))?;
    let mut out = Vec::with_capacity(payload.len() + 6);
    out.extend_from_slice(&length.to_be_bytes());
    out.push(frame_type as u8);
    out.push(encoding as u8);
    out.extend_from_slice(payload);
    match tokio::time::timeout(WRITE_TIMEOUT, async {
        writer.write_all(&out).await?;
        writer.flush().await
    })
    .await
    {
        Ok(result) => result.map_err(Into::into),
        Err(_) => Err(IpcError::Io(std::io::Error::new(
            std::io::ErrorKind::TimedOut,
            "ipc frame write timeout",
        ))),
    }
}

pub async fn write_body<W: AsyncWrite + Unpin, T: Serialize>(
    writer: &mut W,
    frame_type: FrameType,
    encoding: FrameEncoding,
    body: &T,
) -> Result<()> {
    let payload = encode_body(body, encoding)?;
    write_frame(writer, frame_type, encoding, &payload).await
}

pub async fn read_frame<R: AsyncRead + Unpin>(reader: &mut R) -> Result<Frame> {
    let mut length_bytes = [0u8; 4];
    reader.read_exact(&mut length_bytes).await?;
    let length = u32::from_be_bytes(length_bytes) as usize;
    if length < 2 {
        return Err(IpcError::Protocol(format!(
            "frame length < 2 (malformed): {length}"
        )));
    }
    if length > MAX_FRAME_PAYLOAD {
        return Err(IpcError::Protocol(format!(
            "frame payload too large: {length}"
        )));
    }
    let mut meta = [0u8; 2];
    reader.read_exact(&mut meta).await?;
    let frame_type = FrameType::try_from(meta[0])?;
    let encoding = FrameEncoding::try_from(meta[1])?;
    let mut payload = vec![0u8; length - 2];
    reader.read_exact(&mut payload).await?;
    Ok(Frame {
        frame_type,
        encoding,
        payload,
    })
}

pub fn encode_full_frame(
    frame_type: FrameType,
    encoding: FrameEncoding,
    payload: &[u8],
) -> Vec<u8> {
    let length = u32::try_from(payload.len() + 2).expect("frame length fits u32");
    let mut out = Vec::with_capacity(6 + payload.len());
    out.extend_from_slice(&length.to_be_bytes());
    out.push(frame_type as u8);
    out.push(encoding as u8);
    out.extend_from_slice(payload);
    out
}
