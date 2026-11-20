//! Stable, dependency-light wire formats for TQSDK WebAssembly extensions.
//!
//! TQW1 is the existing indicator ABI: a 24-byte little-endian header followed
//! by parameters and five OHLCV planes. TQW2 adds a schema/field descriptor
//! and is intended for strategy events and richer market data. Both formats
//! are deliberately linear-memory based and require no host imports.

use serde::{Deserialize, Serialize};

pub const TQW1_MAGIC: u32 = 0x3157_5154; // "TQW1" little-endian
pub const TQW2_MAGIC: u32 = 0x3257_5154; // "TQW2" little-endian
pub const TQW1_ABI: u32 = 1;
pub const TQW2_ABI: u32 = 2;
pub const TQW1_HEADER_BYTES: usize = 24;
pub const TQW2_HEADER_BYTES: usize = 32;
pub const MAX_BARS: usize = 20_000;
pub const MAX_PARAMS: usize = 8;
pub const MAX_OUTPUTS: usize = 16;
pub const MAX_EVENT_BYTES: usize = 8 * 1024 * 1024;
pub const MAX_ACTION_BYTES: usize = 1024 * 1024;

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum ExtensionKind {
    #[default]
    Indicator,
    Strategy,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct AbiVersion {
    pub name: String,
    pub version: u32,
}

impl Default for AbiVersion {
    fn default() -> Self {
        Self {
            name: "tqsdk-indicator".into(),
            version: 1,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct AbiLimits {
    #[serde(default = "default_max_bars")]
    pub max_bars: usize,
    #[serde(default = "default_memory_mb")]
    pub max_memory_mb: u64,
    #[serde(default = "default_fuel")]
    pub max_fuel: u64,
    #[serde(default = "default_epoch")]
    pub epoch_ms: u64,
}

fn default_max_bars() -> usize {
    MAX_BARS
}
fn default_memory_mb() -> u64 {
    64
}
fn default_fuel() -> u64 {
    50_000_000
}
fn default_epoch() -> u64 {
    500
}

impl Default for AbiLimits {
    fn default() -> Self {
        Self {
            max_bars: MAX_BARS,
            max_memory_mb: 64,
            max_fuel: 50_000_000,
            epoch_ms: 500,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ExtensionManifest {
    pub schema: u32,
    pub id: String,
    pub name: String,
    pub version: String,
    #[serde(default)]
    pub kind: ExtensionKind,
    #[serde(default)]
    pub abi: AbiVersion,
    pub entry: String,
    #[serde(default)]
    pub capabilities: Vec<String>,
    #[serde(default)]
    pub integrity: Option<Integrity>,
    #[serde(default)]
    pub limits: AbiLimits,
    #[serde(default)]
    pub params: Vec<serde_json::Value>,
    #[serde(default)]
    pub outputs: Vec<serde_json::Value>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Integrity {
    #[serde(default)]
    pub sha256: Option<String>,
    #[serde(default)]
    pub signature: Option<String>,
    #[serde(default)]
    pub public_key: Option<String>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Tqw1Header {
    pub bars: u32,
    pub params: u32,
    pub outputs: u32,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Tqw2Header {
    pub kind: u32,
    pub payload_len: u32,
    pub flags: u32,
    pub reserved: u32,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum AbiError {
    TooShort,
    BadMagic,
    BadVersion,
    LimitExceeded,
    LengthMismatch,
}

impl std::fmt::Display for AbiError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(match self {
            Self::TooShort => "input is shorter than the header",
            Self::BadMagic => "bad ABI magic",
            Self::BadVersion => "unsupported ABI version",
            Self::LimitExceeded => "ABI input exceeds a safety limit",
            Self::LengthMismatch => "ABI payload length does not match the header",
        })
    }
}

impl std::error::Error for AbiError {}

fn u32_at(bytes: &[u8], offset: usize) -> Result<u32, AbiError> {
    let part = bytes.get(offset..offset + 4).ok_or(AbiError::TooShort)?;
    Ok(u32::from_le_bytes([part[0], part[1], part[2], part[3]]))
}

fn put_u32(bytes: &mut [u8], offset: usize, value: u32) {
    bytes[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
}

impl Tqw1Header {
    pub fn decode(bytes: &[u8]) -> Result<Self, AbiError> {
        if bytes.len() < TQW1_HEADER_BYTES {
            return Err(AbiError::TooShort);
        }
        if u32_at(bytes, 0)? != TQW1_MAGIC {
            return Err(AbiError::BadMagic);
        }
        if u32_at(bytes, 4)? != TQW1_ABI {
            return Err(AbiError::BadVersion);
        }
        let header = Self {
            bars: u32_at(bytes, 8)?,
            params: u32_at(bytes, 12)?,
            outputs: u32_at(bytes, 16)?,
        };
        if header.bars as usize > MAX_BARS
            || header.params as usize > MAX_PARAMS
            || header.outputs == 0
            || header.outputs as usize > MAX_OUTPUTS
        {
            return Err(AbiError::LimitExceeded);
        }
        let expected =
            TQW1_HEADER_BYTES + header.params as usize * 8 + 5 * header.bars as usize * 8;
        if bytes.len() != expected {
            return Err(AbiError::LengthMismatch);
        }
        Ok(header)
    }

    pub fn encode(self) -> Vec<u8> {
        let mut out = vec![0u8; TQW1_HEADER_BYTES];
        put_u32(&mut out, 0, TQW1_MAGIC);
        put_u32(&mut out, 4, TQW1_ABI);
        put_u32(&mut out, 8, self.bars);
        put_u32(&mut out, 12, self.params);
        put_u32(&mut out, 16, self.outputs);
        out
    }
}

impl Tqw2Header {
    pub fn decode(bytes: &[u8]) -> Result<Self, AbiError> {
        if bytes.len() < TQW2_HEADER_BYTES {
            return Err(AbiError::TooShort);
        }
        if u32_at(bytes, 0)? != TQW2_MAGIC {
            return Err(AbiError::BadMagic);
        }
        if u32_at(bytes, 4)? != TQW2_ABI {
            return Err(AbiError::BadVersion);
        }
        let header = Self {
            kind: u32_at(bytes, 8)?,
            payload_len: u32_at(bytes, 12)?,
            flags: u32_at(bytes, 16)?,
            reserved: u32_at(bytes, 20)?,
        };
        if header.payload_len as usize > MAX_EVENT_BYTES {
            return Err(AbiError::LimitExceeded);
        }
        if bytes.len() != TQW2_HEADER_BYTES + header.payload_len as usize {
            return Err(AbiError::LengthMismatch);
        }
        Ok(header)
    }

    pub fn encode(self, payload: &[u8]) -> Result<Vec<u8>, AbiError> {
        if payload.len() > MAX_EVENT_BYTES {
            return Err(AbiError::LimitExceeded);
        }
        let mut out = vec![0u8; TQW2_HEADER_BYTES];
        put_u32(&mut out, 0, TQW2_MAGIC);
        put_u32(&mut out, 4, TQW2_ABI);
        put_u32(&mut out, 8, self.kind);
        put_u32(&mut out, 12, payload.len() as u32);
        put_u32(&mut out, 16, self.flags);
        put_u32(&mut out, 20, self.reserved);
        out.extend_from_slice(payload);
        Ok(out)
    }
}

/// Strategy event kinds are deliberately small and stable.
pub mod strategy {
    pub const INIT: u32 = 1;
    pub const BAR: u32 = 2;
    pub const TICK: u32 = 3;
    pub const ORDER_UPDATE: u32 = 4;
    pub const TIMER: u32 = 5;
    pub const SHUTDOWN: u32 = 6;
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tqw1_roundtrip_and_bounds() {
        let header = Tqw1Header {
            bars: 3,
            params: 2,
            outputs: 1,
        };
        let mut bytes = header.encode();
        bytes.extend_from_slice(&[0u8; (2 + 5 * 3) * 8]);
        assert_eq!(Tqw1Header::decode(&bytes).unwrap(), header);
        assert_eq!(Tqw1Header::decode(&bytes[..20]), Err(AbiError::TooShort));
        bytes[0] = 0;
        assert_eq!(Tqw1Header::decode(&bytes), Err(AbiError::BadMagic));
    }

    #[test]
    fn tqw2_roundtrip_rejects_oversize_payload() {
        let payload = [1u8, 2, 3];
        let bytes = Tqw2Header {
            kind: strategy::BAR,
            payload_len: 3,
            flags: 0,
            reserved: 0,
        }
        .encode(&payload)
        .unwrap();
        assert_eq!(Tqw2Header::decode(&bytes).unwrap().payload_len, 3);
        let too_big = vec![0u8; MAX_EVENT_BYTES + 1];
        assert_eq!(
            Tqw2Header {
                kind: 1,
                payload_len: 0,
                flags: 0,
                reserved: 0
            }
            .encode(&too_big),
            Err(AbiError::LimitExceeded)
        );
    }
}
