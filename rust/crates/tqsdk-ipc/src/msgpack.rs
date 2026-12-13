//! Minimal MessagePack codec for the IPC wire format.
//!
//! The C++ side uses nlohmann::json::to_msgpack/from_msgpack. This module
//! implements the subset that the frozen IPC schema uses: null, bool, integers,
//! float64, strings, arrays and string-keyed maps. It deliberately rejects
//! extension/time/binary types instead of guessing.

use serde_json::{Map, Number, Value};

use crate::error::{IpcError, Result};

const MAX_DEPTH: usize = 128;

pub fn encode(value: &Value) -> Vec<u8> {
    let mut out = Vec::new();
    encode_into(value, &mut out);
    out
}

pub fn decode(bytes: &[u8]) -> Result<Value> {
    let mut cursor = Cursor { bytes, pos: 0 };
    let value = decode_value(&mut cursor, 0)?;
    if cursor.pos != bytes.len() {
        return Err(IpcError::Msgpack(format!(
            "trailing bytes: decoded {} of {}",
            cursor.pos,
            bytes.len()
        )));
    }
    Ok(value)
}

fn encode_into(value: &Value, out: &mut Vec<u8>) {
    match value {
        Value::Null => out.push(0xc0),
        Value::Bool(false) => out.push(0xc2),
        Value::Bool(true) => out.push(0xc3),
        Value::Number(number) => encode_number(number, out),
        Value::String(text) => encode_str(text, out),
        Value::Array(items) => {
            encode_array_header(items.len(), out);
            for item in items {
                encode_into(item, out);
            }
        }
        Value::Object(map) => {
            encode_map_header(map.len(), out);
            for (key, item) in map {
                encode_str(key, out);
                encode_into(item, out);
            }
        }
    }
}

fn encode_number(number: &Number, out: &mut Vec<u8>) {
    if let Some(value) = number.as_i64() {
        encode_i64(value, out);
        return;
    }
    if let Some(value) = number.as_u64() {
        encode_u64(value, out);
        return;
    }
    let value = number.as_f64().unwrap_or(f64::NAN);
    out.push(0xcb);
    out.extend_from_slice(&value.to_be_bytes());
}

fn encode_i64(value: i64, out: &mut Vec<u8>) {
    if value >= 0 {
        encode_u64(value as u64, out);
        return;
    }
    if value >= -32 {
        out.push(value as i8 as u8);
    } else if value >= i8::MIN as i64 {
        out.push(0xd0);
        out.push(value as i8 as u8);
    } else if value >= i16::MIN as i64 {
        out.push(0xd1);
        out.extend_from_slice(&(value as i16).to_be_bytes());
    } else if value >= i32::MIN as i64 {
        out.push(0xd2);
        out.extend_from_slice(&(value as i32).to_be_bytes());
    } else {
        out.push(0xd3);
        out.extend_from_slice(&value.to_be_bytes());
    }
}

fn encode_u64(value: u64, out: &mut Vec<u8>) {
    if value <= 0x7f {
        out.push(value as u8);
    } else if value <= u8::MAX as u64 {
        out.push(0xcc);
        out.push(value as u8);
    } else if value <= u16::MAX as u64 {
        out.push(0xcd);
        out.extend_from_slice(&(value as u16).to_be_bytes());
    } else if value <= u32::MAX as u64 {
        out.push(0xce);
        out.extend_from_slice(&(value as u32).to_be_bytes());
    } else {
        out.push(0xcf);
        out.extend_from_slice(&value.to_be_bytes());
    }
}

fn encode_str(text: &str, out: &mut Vec<u8>) {
    let bytes = text.as_bytes();
    let len = bytes.len();
    if len <= 31 {
        out.push(0xa0 | len as u8);
    } else if len <= u8::MAX as usize {
        out.push(0xd9);
        out.push(len as u8);
    } else if len <= u16::MAX as usize {
        out.push(0xda);
        out.extend_from_slice(&(len as u16).to_be_bytes());
    } else {
        out.push(0xdb);
        out.extend_from_slice(&(len as u32).to_be_bytes());
    }
    out.extend_from_slice(bytes);
}

fn encode_array_header(len: usize, out: &mut Vec<u8>) {
    if len <= 15 {
        out.push(0x90 | len as u8);
    } else if len <= u16::MAX as usize {
        out.push(0xdc);
        out.extend_from_slice(&(len as u16).to_be_bytes());
    } else {
        out.push(0xdd);
        out.extend_from_slice(&(len as u32).to_be_bytes());
    }
}

fn encode_map_header(len: usize, out: &mut Vec<u8>) {
    if len <= 15 {
        out.push(0x80 | len as u8);
    } else if len <= u16::MAX as usize {
        out.push(0xde);
        out.extend_from_slice(&(len as u16).to_be_bytes());
    } else {
        out.push(0xdf);
        out.extend_from_slice(&(len as u32).to_be_bytes());
    }
}

struct Cursor<'a> {
    bytes: &'a [u8],
    pos: usize,
}

impl<'a> Cursor<'a> {
    fn take(&mut self, len: usize) -> Result<&'a [u8]> {
        let end = self
            .pos
            .checked_add(len)
            .ok_or_else(|| IpcError::Msgpack("length overflow".to_string()))?;
        if end > self.bytes.len() {
            return Err(IpcError::Msgpack("truncated payload".to_string()));
        }
        let slice = &self.bytes[self.pos..end];
        self.pos = end;
        Ok(slice)
    }

    fn u8(&mut self) -> Result<u8> {
        Ok(self.take(1)?[0])
    }

    fn u16(&mut self) -> Result<u16> {
        let bytes = self.take(2)?;
        Ok(u16::from_be_bytes([bytes[0], bytes[1]]))
    }

    fn u32(&mut self) -> Result<u32> {
        let bytes = self.take(4)?;
        Ok(u32::from_be_bytes([bytes[0], bytes[1], bytes[2], bytes[3]]))
    }

    fn u64(&mut self) -> Result<u64> {
        let bytes = self.take(8)?;
        Ok(u64::from_be_bytes([
            bytes[0], bytes[1], bytes[2], bytes[3], bytes[4], bytes[5], bytes[6], bytes[7],
        ]))
    }
}

fn decode_value(cursor: &mut Cursor<'_>, depth: usize) -> Result<Value> {
    if depth > MAX_DEPTH {
        return Err(IpcError::Msgpack("nesting too deep".to_string()));
    }
    let marker = cursor.u8()?;
    match marker {
        0x00..=0x7f => Ok(Value::from(marker)),
        0xe0..=0xff => Ok(Value::from(marker as i8)),
        0x80..=0x8f => decode_map(cursor, (marker & 0x0f) as usize, depth),
        0x90..=0x9f => decode_array(cursor, (marker & 0x0f) as usize, depth),
        0xa0..=0xbf => decode_str(cursor, (marker & 0x1f) as usize),
        0xc0 => Ok(Value::Null),
        0xc2 => Ok(Value::Bool(false)),
        0xc3 => Ok(Value::Bool(true)),
        0xca => {
            let bytes = cursor.take(4)?;
            let value = f32::from_be_bytes([bytes[0], bytes[1], bytes[2], bytes[3]]) as f64;
            Ok(number_or_null(value))
        }
        0xcb => {
            let bytes = cursor.take(8)?;
            let value = f64::from_be_bytes([
                bytes[0], bytes[1], bytes[2], bytes[3], bytes[4], bytes[5], bytes[6], bytes[7],
            ]);
            Ok(number_or_null(value))
        }
        0xcc => Ok(Value::from(cursor.u8()?)),
        0xcd => Ok(Value::from(cursor.u16()?)),
        0xce => Ok(Value::from(cursor.u32()?)),
        0xcf => Ok(Value::from(cursor.u64()?)),
        0xd0 => Ok(Value::from(cursor.u8()? as i8)),
        0xd1 => {
            let bytes = cursor.take(2)?;
            Ok(Value::from(i16::from_be_bytes([bytes[0], bytes[1]])))
        }
        0xd2 => {
            let bytes = cursor.take(4)?;
            Ok(Value::from(i32::from_be_bytes([
                bytes[0], bytes[1], bytes[2], bytes[3],
            ])))
        }
        0xd3 => {
            let bytes = cursor.take(8)?;
            Ok(Value::from(i64::from_be_bytes([
                bytes[0], bytes[1], bytes[2], bytes[3], bytes[4], bytes[5], bytes[6], bytes[7],
            ])))
        }
        0xd9 => {
            let len = cursor.u8()? as usize;
            decode_str(cursor, len)
        }
        0xda => {
            let len = cursor.u16()? as usize;
            decode_str(cursor, len)
        }
        0xdb => {
            let len = cursor.u32()? as usize;
            decode_str(cursor, len)
        }
        0xdc => {
            let len = cursor.u16()? as usize;
            decode_array(cursor, len, depth)
        }
        0xdd => {
            let len = cursor.u32()? as usize;
            decode_array(cursor, len, depth)
        }
        0xde => {
            let len = cursor.u16()? as usize;
            decode_map(cursor, len, depth)
        }
        0xdf => {
            let len = cursor.u32()? as usize;
            decode_map(cursor, len, depth)
        }
        other => Err(IpcError::Msgpack(format!(
            "unsupported msgpack marker 0x{other:02x}"
        ))),
    }
}

fn number_or_null(value: f64) -> Value {
    Number::from_f64(value).map_or(Value::Null, Value::Number)
}

fn decode_str(cursor: &mut Cursor<'_>, len: usize) -> Result<Value> {
    let bytes = cursor.take(len)?;
    let text = std::str::from_utf8(bytes)
        .map_err(|error| IpcError::Msgpack(format!("invalid utf-8 string: {error}")))?;
    Ok(Value::String(text.to_string()))
}

fn decode_array(cursor: &mut Cursor<'_>, len: usize, depth: usize) -> Result<Value> {
    let mut items = Vec::with_capacity(len);
    for _ in 0..len {
        items.push(decode_value(cursor, depth + 1)?);
    }
    Ok(Value::Array(items))
}

fn decode_map(cursor: &mut Cursor<'_>, len: usize, depth: usize) -> Result<Value> {
    let mut map = Map::new();
    for _ in 0..len {
        let key = decode_value(cursor, depth + 1)?;
        let Value::String(key) = key else {
            return Err(IpcError::Msgpack("map key must be a string".to_string()));
        };
        map.insert(key, decode_value(cursor, depth + 1)?);
    }
    Ok(Value::Object(map))
}
