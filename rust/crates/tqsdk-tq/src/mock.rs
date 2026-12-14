//! Test-only mock TQ WebSocket server over plain TCP.
//!
//! Production TQ traffic always uses TLS. Tests enable plain transport with
//! [`crate::ws::TestPlain`] (feature `test-support`) to exercise reconnect and
//! subscription state machines without external network access.

use http::header::SEC_WEBSOCKET_EXTENSIONS;
use http::header::SEC_WEBSOCKET_KEY;
use http::{HeaderMap, HeaderName, HeaderValue};
use serde_json::Value;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use ws_pmd::{DecompressedLimit, EncoderConfig, PmdComposition, ServerConfig, ServerHandshake};

use crate::ws::websocket_accept;

const MAX_MESSAGE: usize = 16 * 1024 * 1024;

pub struct MockTqConnection {
    stream: TcpStream,
    decoder: ws_pmd::Decoder,
    encoder: ws_pmd::Encoder,
}

impl MockTqConnection {
    pub async fn accept(listener: &TcpListener) -> Result<Self, String> {
        let (mut stream, _) = listener
            .accept()
            .await
            .map_err(|error| format!("mock accept: {error}"))?;
        let mut request = Vec::new();
        let mut byte = [0u8; 1];
        loop {
            stream
                .read_exact(&mut byte)
                .await
                .map_err(|error| format!("mock request read: {error}"))?;
            request.push(byte[0]);
            if request.ends_with(b"\r\n\r\n") {
                break;
            }
            if request.len() > 64 * 1024 {
                return Err("mock request too large".to_string());
            }
        }
        let text = String::from_utf8_lossy(&request);
        let mut lines = text.split("\r\n");
        let request_line = lines.next().unwrap_or_default();
        if !request_line.starts_with("GET ") {
            return Err(format!("unexpected request line: {request_line}"));
        }
        let mut headers = HeaderMap::new();
        for line in lines {
            let Some((name, value)) = line.split_once(':') else {
                continue;
            };
            let name = HeaderName::from_bytes(name.trim().as_bytes())
                .map_err(|error| format!("mock header name: {error}"))?;
            let value = HeaderValue::from_str(value.trim())
                .map_err(|error| format!("mock header value: {error}"))?;
            headers.append(name, value);
        }
        let key = headers
            .get(SEC_WEBSOCKET_KEY)
            .and_then(|value| value.to_str().ok())
            .ok_or_else(|| "client did not send Sec-WebSocket-Key".to_string())?;
        let accept = websocket_accept(key);
        let handshake = ServerHandshake::accept(ServerConfig::new(), &headers)
            .map_err(|error| format!("mock pmd accept: {error}"))?
            .ok_or_else(|| "client did not offer permessage-deflate".to_string())?;
        let extension = handshake
            .value()
            .to_str()
            .map_err(|error| format!("mock extension header: {error}"))?
            .to_string();
        let response = format!(
            "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\nSec-WebSocket-Extensions: {extension}\r\n\r\n"
        );
        stream
            .write_all(response.as_bytes())
            .await
            .map_err(|error| format!("mock response write: {error}"))?;
        let mut response_headers = HeaderMap::new();
        response_headers.insert(SEC_WEBSOCKET_EXTENSIONS, handshake.value().clone());
        let negotiated = handshake
            .finish(&response_headers, PmdComposition::Compatible)
            .map_err(|error| format!("mock pmd finish: {error}"))?
            .ok_or_else(|| "mock pmd not negotiated".to_string())?;
        let (encoder, decoder) = negotiated.into_codecs(EncoderConfig::default());
        Ok(Self {
            stream,
            decoder,
            encoder,
        })
    }

    pub async fn recv_json(&mut self) -> Result<Value, String> {
        let mut fragments: Option<(bool, Vec<u8>)> = None;
        loop {
            let (fin, rsv1, opcode, payload) = self.read_frame().await?;
            match opcode {
                0x8 => return Err("mock client closed".to_string()),
                0x9 => self.send_frame(0xA, &payload, false).await?,
                0xA => {}
                0x1 | 0x2 => {
                    if fin {
                        let bytes = self.decode_payload(rsv1, &payload)?;
                        return serde_json::from_slice(&bytes)
                            .map_err(|error| format!("mock json decode: {error}"));
                    }
                    fragments = Some((rsv1, payload));
                }
                0x0 => {
                    let Some((compressed, mut buffer)) = fragments.take() else {
                        return Err("mock continuation without fragment".to_string());
                    };
                    buffer.extend_from_slice(&payload);
                    if buffer.len() > MAX_MESSAGE {
                        return Err("mock message too large".to_string());
                    }
                    if fin {
                        let bytes = self.decode_payload(compressed, &buffer)?;
                        return serde_json::from_slice(&bytes)
                            .map_err(|error| format!("mock json decode: {error}"));
                    }
                    fragments = Some((compressed, buffer));
                }
                _ => {}
            }
        }
    }

    pub async fn send_json(&mut self, value: &Value) -> Result<(), String> {
        let text = serde_json::to_vec(value).map_err(|error| error.to_string())?;
        let prepared = self
            .encoder
            .prepare_message(&text)
            .map_err(|error| format!("mock pmd encode: {error}"))?;
        let payload = prepared.as_bytes().to_vec();
        let _ = prepared.commit();
        self.send_frame(0x1, &payload, true).await
    }

    /// Send a text frame split across two WebSocket frames so tests can verify
    /// that a cancelled reader future does not corrupt mid-frame input.
    pub async fn send_fragmented_json(&mut self, value: &Value) -> Result<(), String> {
        let text = serde_json::to_vec(value).map_err(|error| error.to_string())?;
        let mid = text.len() / 2;
        self.send_frame(0x1, &text[..mid], false).await?;
        self.send_frame(0x0, &text[mid..], false).await
    }

    pub async fn send_ping(&mut self, payload: &[u8]) -> Result<(), String> {
        self.send_frame(0x9, payload, false).await
    }

    pub async fn close(mut self) {
        let _ = self.send_frame(0x8, &1000u16.to_be_bytes(), false).await;
        let _ = self.stream.shutdown().await;
    }

    fn decode_payload(&mut self, compressed: bool, payload: &[u8]) -> Result<Vec<u8>, String> {
        if compressed {
            self.decoder
                .decompress(payload, true, DecompressedLimit::bytes(MAX_MESSAGE))
                .map_err(|error| format!("mock pmd decode: {error}"))
        } else {
            Ok(payload.to_vec())
        }
    }

    async fn read_frame(&mut self) -> Result<(bool, bool, u8, Vec<u8>), String> {
        let mut head = [0u8; 2];
        self.stream
            .read_exact(&mut head)
            .await
            .map_err(|error| format!("mock frame header: {error}"))?;
        let fin = head[0] & 0x80 != 0;
        let rsv1 = head[0] & 0x40 != 0;
        let opcode = head[0] & 0x0F;
        let masked = head[1] & 0x80 != 0;
        let length = (head[1] & 0x7F) as usize;
        let length = match length {
            126 => {
                let mut bytes = [0u8; 2];
                self.stream
                    .read_exact(&mut bytes)
                    .await
                    .map_err(|error| format!("mock frame length: {error}"))?;
                u16::from_be_bytes(bytes) as usize
            }
            127 => {
                let mut bytes = [0u8; 8];
                self.stream
                    .read_exact(&mut bytes)
                    .await
                    .map_err(|error| format!("mock frame length: {error}"))?;
                usize::try_from(u64::from_be_bytes(bytes))
                    .map_err(|_| "mock frame length overflow".to_string())?
            }
            value => value,
        };
        if length > MAX_MESSAGE {
            return Err("mock frame too large".to_string());
        }
        let mask = if masked {
            let mut bytes = [0u8; 4];
            self.stream
                .read_exact(&mut bytes)
                .await
                .map_err(|error| format!("mock frame mask: {error}"))?;
            Some(bytes)
        } else {
            None
        };
        let mut payload = vec![0u8; length];
        self.stream
            .read_exact(&mut payload)
            .await
            .map_err(|error| format!("mock frame payload: {error}"))?;
        if let Some(mask) = mask {
            for (index, byte) in payload.iter_mut().enumerate() {
                *byte ^= mask[index % 4];
            }
        }
        Ok((fin, rsv1, opcode, payload))
    }

    async fn send_frame(&mut self, opcode: u8, payload: &[u8], rsv1: bool) -> Result<(), String> {
        let mut frame = Vec::with_capacity(payload.len() + 10);
        frame.push(0x80 | if rsv1 { 0x40 } else { 0 } | opcode);
        if payload.len() < 126 {
            frame.push(payload.len() as u8);
        } else if payload.len() <= u16::MAX as usize {
            frame.push(126);
            frame.extend_from_slice(&(payload.len() as u16).to_be_bytes());
        } else {
            frame.push(127);
            frame.extend_from_slice(&(payload.len() as u64).to_be_bytes());
        }
        frame.extend_from_slice(payload);
        self.stream
            .write_all(&frame)
            .await
            .map_err(|error| format!("mock frame write: {error}"))
    }
}
