//! Cancellation-safe TQ WebSocket + permessage-deflate client.
//!
//! The connection is split into a reader task and a writer task after the HTTP
//! upgrade. Callers only await an event channel whose `recv` is cancel-safe, so
//! a `tokio::select!` branch being dropped can never corrupt a partially-read
//! frame.

use std::sync::Arc;
#[cfg(feature = "test-support")]
use std::sync::atomic::{AtomicUsize, Ordering};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use base64::Engine;
use base64::engine::general_purpose::STANDARD as BASE64;
use http::header::{CONNECTION, HOST, UPGRADE};
use http::{HeaderMap, HeaderValue};
use rustls::RootCertStore;
use sha1::{Digest, Sha1};
use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt};
use tokio::net::TcpStream;
use tokio::sync::{mpsc, oneshot};
use tokio::task::JoinHandle;
use tokio_rustls::TlsConnector;
use tokio_rustls::rustls::{ClientConfig, pki_types::ServerName};
use ws_pmd::{
    ClientConfig as PmdClientConfig, ClientOffer, DecompressedLimit, EncoderConfig, PmdComposition,
};

use crate::protocol::{TqMessage, TqRequest};

const MAX_MESSAGE: usize = 16 * 1024 * 1024;
const CONNECT_TIMEOUT: Duration = Duration::from_secs(10);
const WRITE_TIMEOUT: Duration = Duration::from_secs(10);
const EVENT_QUEUE: usize = 1024;

trait TqStream: AsyncRead + AsyncWrite + Unpin + Send {}
impl<T: AsyncRead + AsyncWrite + Unpin + Send> TqStream for T {}

#[cfg(feature = "test-support")]
static TEST_PLAIN: AtomicUsize = AtomicUsize::new(0);

/// Keeps plain-TCP test transport enabled while at least one test guard is
/// alive, so concurrent unit tests cannot disable each other's mock server.
#[cfg(feature = "test-support")]
#[doc(hidden)]
pub struct TestPlain;

#[cfg(feature = "test-support")]
impl TestPlain {
    pub fn enable() -> Self {
        TEST_PLAIN.fetch_add(1, Ordering::SeqCst);
        Self
    }
}

#[cfg(feature = "test-support")]
impl Drop for TestPlain {
    fn drop(&mut self) {
        TEST_PLAIN.fetch_sub(1, Ordering::SeqCst);
    }
}

#[cfg(feature = "test-support")]
fn plain_test_transport_enabled() -> bool {
    TEST_PLAIN.load(Ordering::SeqCst) > 0
}

#[allow(deprecated)]
fn install_rustls_provider() {
    let _ = rustls::crypto::ring::default_provider().install_default();
}

enum WritePayload {
    Json(Vec<u8>),
    Pong(Vec<u8>),
}

struct WriteRequest {
    payload: WritePayload,
    reply: Option<oneshot::Sender<Result<(), String>>>,
}

pub struct TqWs {
    writer_tx: mpsc::Sender<WriteRequest>,
    events: mpsc::Receiver<Result<serde_json::Value, String>>,
    reader_task: JoinHandle<()>,
    writer_task: JoinHandle<()>,
    closed: bool,
}

impl TqWs {
    pub async fn connect(
        host: &str,
        port: u16,
        path: &str,
        authorization: Option<&str>,
    ) -> Result<Self, String> {
        Self::connect_with_proxy(host, port, path, authorization, None).await
    }

    pub async fn connect_with_proxy(
        host: &str,
        port: u16,
        path: &str,
        authorization: Option<&str>,
        proxy: Option<&str>,
    ) -> Result<Self, String> {
        tokio::time::timeout(
            CONNECT_TIMEOUT,
            Self::connect_inner(host, port, path, authorization, proxy),
        )
        .await
        .map_err(|_| format!("TQ websocket connect timed out after {host}:{port}"))?
    }

    async fn connect_inner(
        host: &str,
        port: u16,
        path: &str,
        authorization: Option<&str>,
        proxy: Option<&str>,
    ) -> Result<Self, String> {
        let tcp = open_tcp(host, port, proxy).await?;
        tcp.set_nodelay(true).ok();
        let stream: Box<dyn TqStream> = {
            #[cfg(feature = "test-support")]
            if plain_test_transport_enabled() {
                Box::new(tcp)
            } else {
                Self::tls_stream(host, tcp).await?
            }
            #[cfg(not(feature = "test-support"))]
            {
                Self::tls_stream(host, tcp).await?
            }
        };
        let host_header = host_header(host, port);
        Self::handshake(stream, host, &host_header, path, authorization).await
    }

    async fn tls_stream(host: &str, tcp: TcpStream) -> Result<Box<dyn TqStream>, String> {
        install_rustls_provider();
        let roots = RootCertStore::from_iter(webpki_roots::TLS_SERVER_ROOTS.iter().cloned());
        let mut config = ClientConfig::builder()
            .with_root_certificates(roots)
            .with_no_client_auth();
        config.alpn_protocols = vec![b"http/1.1".to_vec()];
        let connector = TlsConnector::from(Arc::new(config));
        let server_name = ServerName::try_from(host.to_string())
            .map_err(|error| format!("invalid TLS server name: {error}"))?;
        let stream = connector
            .connect(server_name, tcp)
            .await
            .map_err(|error| format!("tls handshake: {error}"))?;
        Ok(Box::new(stream))
    }

    async fn handshake(
        mut stream: Box<dyn TqStream>,
        host: &str,
        host_header: &str,
        path: &str,
        authorization: Option<&str>,
    ) -> Result<Self, String> {
        let key = websocket_key();
        let expected_accept = websocket_accept(&key);
        let mut headers = HeaderMap::new();
        headers.insert(
            HOST,
            HeaderValue::from_str(host_header).map_err(|error| error.to_string())?,
        );
        headers.insert(UPGRADE, HeaderValue::from_static("websocket"));
        headers.insert(CONNECTION, HeaderValue::from_static("Upgrade"));
        headers.insert(
            "Sec-WebSocket-Key",
            HeaderValue::from_str(&key).map_err(|error| error.to_string())?,
        );
        headers.insert("Sec-WebSocket-Version", HeaderValue::from_static("13"));
        headers.insert(
            "User-Agent",
            HeaderValue::from_static(concat!("tqsdk-tq/", env!("CARGO_PKG_VERSION"))),
        );
        if let Some(authorization) = authorization
            && !authorization.is_empty()
        {
            headers.insert(
                "Authorization",
                HeaderValue::from_str(authorization).map_err(|error| error.to_string())?,
            );
        }
        let offer = ClientOffer::install(PmdClientConfig::new(), &mut headers)
            .map_err(|error| format!("pmd offer: {error}"))?;
        let handshake = offer
            .seal(&headers)
            .map_err(|error| format!("pmd seal: {error}"))?;

        let mut request = format!("GET {path} HTTP/1.1\r\n");
        for (name, value) in &headers {
            request.push_str(name.as_str());
            request.push_str(": ");
            request.push_str(value.to_str().unwrap_or(""));
            request.push_str("\r\n");
        }
        request.push_str("\r\n");
        stream
            .write_all(request.as_bytes())
            .await
            .map_err(|error| format!("ws request write: {error}"))?;

        let (status, response_headers) = read_http_response(&mut stream).await?;
        if status != 101 {
            return Err(format!(
                "TQ websocket rejected handshake with HTTP {status}"
            ));
        }
        validate_upgrade_response(&response_headers, &expected_accept)?;
        let negotiated = handshake
            .finish(&response_headers, PmdComposition::Compatible)
            .map_err(|error| format!("pmd negotiation: {error}"))?
            .ok_or_else(|| "TQ server did not negotiate permessage-deflate".to_string())?;
        let (encoder, decoder) = negotiated.into_codecs(EncoderConfig::default());

        let (read_half, write_half) = tokio::io::split(stream);
        let (event_tx, event_rx) = mpsc::channel(EVENT_QUEUE);
        let (writer_tx, writer_rx) = mpsc::channel(EVENT_QUEUE);
        let writer_events = event_tx.clone();
        let reader_writer = writer_tx.clone();
        let writer_task = tokio::spawn(writer_loop(write_half, encoder, writer_rx, writer_events));
        let reader_task = tokio::spawn(reader_loop(read_half, decoder, event_tx, reader_writer));
        tracing::debug!(host, path, "TQ websocket connected");
        Ok(Self {
            writer_tx,
            events: event_rx,
            reader_task,
            writer_task,
            closed: false,
        })
    }

    pub async fn connect_url(url: &str, authorization: Option<&str>) -> Result<Self, String> {
        let Some(rest) = url.strip_prefix("wss://") else {
            return Err(format!("only wss:// is supported: {url}"));
        };
        let (authority, path) = match rest.split_once('/') {
            Some((authority, path)) => (authority, format!("/{path}")),
            None => (rest, "/".to_string()),
        };
        let (host, port) = parse_ws_authority(authority)
            .map_err(|error| format!("invalid TQ websocket URL {url}: {error}"))?;
        Self::connect(&host, port, &path, authorization).await
    }

    pub async fn send_request(&mut self, request: &TqRequest) -> Result<(), String> {
        let bytes = request.to_json_vec().map_err(|error| error.to_string())?;
        self.send_payload(WritePayload::Json(bytes)).await
    }

    pub async fn send_json(&mut self, value: &serde_json::Value) -> Result<(), String> {
        let bytes = serde_json::to_vec(value).map_err(|error| error.to_string())?;
        self.send_payload(WritePayload::Json(bytes)).await
    }

    async fn send_payload(&mut self, payload: WritePayload) -> Result<(), String> {
        if self.closed {
            return Err("TQ websocket is closed".to_string());
        }
        let (reply, rx) = oneshot::channel();
        self.writer_tx
            .send(WriteRequest {
                payload,
                reply: Some(reply),
            })
            .await
            .map_err(|_| "TQ websocket writer stopped".to_string())?;
        match tokio::time::timeout(WRITE_TIMEOUT, rx).await {
            Ok(Ok(result)) => {
                if result.is_err() {
                    self.shutdown();
                }
                result
            }
            Ok(Err(_)) => {
                self.shutdown();
                Err("TQ websocket writer stopped".to_string())
            }
            Err(_) => {
                self.shutdown();
                Err("TQ websocket write timed out".to_string())
            }
        }
    }

    /// Receive the next raw JSON message. This is cancel-safe because it only
    /// awaits a channel receiver owned by the caller.
    pub async fn recv_json(&mut self) -> Result<serde_json::Value, String> {
        if self.closed {
            return Err("TQ websocket is closed".to_string());
        }
        match self.events.recv().await {
            Some(Ok(value)) => Ok(value),
            Some(Err(error)) => {
                self.shutdown();
                Err(error)
            }
            None => {
                self.shutdown();
                Err("TQ websocket closed".to_string())
            }
        }
    }

    /// Receive and decode the next typed TQ message. Cancel-safe for the same
    /// reason as [`Self::recv_json`].
    pub async fn recv_message(&mut self) -> Result<TqMessage, String> {
        let value = self.recv_json().await?;
        serde_json::from_value(value).map_err(|error| format!("TQ message decode: {error}"))
    }

    fn shutdown(&mut self) {
        if !self.closed {
            self.closed = true;
            self.reader_task.abort();
            self.writer_task.abort();
        }
    }
}

impl Drop for TqWs {
    fn drop(&mut self) {
        self.shutdown();
    }
}

async fn writer_loop(
    mut writer: tokio::io::WriteHalf<Box<dyn TqStream>>,
    mut encoder: ws_pmd::Encoder,
    mut rx: mpsc::Receiver<WriteRequest>,
    events: mpsc::Sender<Result<serde_json::Value, String>>,
) {
    while let Some(request) = rx.recv().await {
        let result = write_request(&mut writer, &mut encoder, request.payload).await;
        let failed = result.is_err();
        if let Some(reply) = request.reply {
            let _ = reply.send(result.clone());
        }
        if failed {
            let message = result
                .err()
                .unwrap_or_else(|| "ws write failed".to_string());
            let _ = events.send(Err(message)).await;
            break;
        }
    }
}

async fn write_request(
    writer: &mut tokio::io::WriteHalf<Box<dyn TqStream>>,
    encoder: &mut ws_pmd::Encoder,
    payload: WritePayload,
) -> Result<(), String> {
    match payload {
        WritePayload::Json(bytes) => {
            let prepared = encoder
                .prepare_message(&bytes)
                .map_err(|error| format!("pmd encode: {error}"))?;
            let encoded = prepared.as_bytes().to_vec();
            let _ = prepared.commit();
            send_frame(writer, 0x1, &encoded, true).await
        }
        WritePayload::Pong(bytes) => send_frame(writer, 0xA, &bytes, false).await,
    }
}

async fn reader_loop(
    mut reader: tokio::io::ReadHalf<Box<dyn TqStream>>,
    mut decoder: ws_pmd::Decoder,
    events: mpsc::Sender<Result<serde_json::Value, String>>,
    writer_tx: mpsc::Sender<WriteRequest>,
) {
    let mut fragments: Option<(bool, Vec<u8>)> = None;
    loop {
        let (fin, rsv1, opcode, payload) = match read_frame(&mut reader).await {
            Ok(frame) => frame,
            Err(error) => {
                let _ = events.send(Err(error)).await;
                break;
            }
        };
        match opcode {
            0x8 => {
                let code = payload
                    .get(..2)
                    .map(|bytes| u16::from_be_bytes([bytes[0], bytes[1]]))
                    .unwrap_or(0);
                let reason = payload
                    .get(2..)
                    .map(|bytes| String::from_utf8_lossy(bytes).into_owned())
                    .unwrap_or_default();
                let _ = events
                    .send(Err(format!(
                        "TQ websocket closed code={code} reason={reason}"
                    )))
                    .await;
                break;
            }
            0x9 => {
                if writer_tx
                    .send(WriteRequest {
                        payload: WritePayload::Pong(payload),
                        reply: None,
                    })
                    .await
                    .is_err()
                {
                    let _ = events
                        .send(Err("TQ websocket writer unavailable".to_string()))
                        .await;
                    break;
                }
            }
            0xA => {}
            0x1 | 0x2 => {
                if fragments.is_some() {
                    let _ = events
                        .send(Err("TQ websocket interleaved data frame".to_string()))
                        .await;
                    break;
                }
                if fin {
                    match finish_message(&mut decoder, rsv1, payload) {
                        Ok(value) => {
                            if events.send(Ok(value)).await.is_err() {
                                break;
                            }
                        }
                        Err(error) => {
                            let _ = events.send(Err(error)).await;
                            break;
                        }
                    }
                } else {
                    fragments = Some((rsv1, payload));
                }
            }
            0x0 => {
                if rsv1 {
                    let _ = events
                        .send(Err(
                            "TQ websocket continuation frame must not set RSV1".to_string()
                        ))
                        .await;
                    break;
                }
                let Some((compressed, mut buffer)) = fragments.take() else {
                    let _ = events
                        .send(Err("TQ websocket continuation without fragment".to_string()))
                        .await;
                    break;
                };
                if buffer.len().saturating_add(payload.len()) > MAX_MESSAGE {
                    let _ = events
                        .send(Err("TQ websocket message too large".to_string()))
                        .await;
                    break;
                }
                buffer.extend_from_slice(&payload);
                if fin {
                    match finish_message(&mut decoder, compressed, buffer) {
                        Ok(value) => {
                            if events.send(Ok(value)).await.is_err() {
                                break;
                            }
                        }
                        Err(error) => {
                            let _ = events.send(Err(error)).await;
                            break;
                        }
                    }
                } else {
                    fragments = Some((compressed, buffer));
                }
            }
            other => {
                let _ = events
                    .send(Err(format!(
                        "TQ websocket unsupported opcode 0x{other:02x}"
                    )))
                    .await;
                break;
            }
        }
    }
}

fn finish_message(
    decoder: &mut ws_pmd::Decoder,
    compressed: bool,
    payload: Vec<u8>,
) -> Result<serde_json::Value, String> {
    let bytes = if compressed {
        match decoder.decompress(&payload, true, DecompressedLimit::bytes(MAX_MESSAGE)) {
            Ok(bytes) => bytes,
            Err(error) => {
                tracing::warn!(
                    len = payload.len(),
                    head = ?&payload[..payload.len().min(8)],
                    %error,
                    "TQ PMD decode failed"
                );
                return Err(format!("TQ PMD decode failed: {error}"));
            }
        }
    } else {
        payload
    };
    serde_json::from_slice(&bytes).map_err(|error| format!("TQ json decode: {error}"))
}

/// Compute the RFC 6455 `Sec-WebSocket-Accept` value for a key.
pub fn websocket_accept(key: &str) -> String {
    let mut hasher = Sha1::new();
    hasher.update(key.trim().as_bytes());
    hasher.update(b"258EAFA5-E914-47DA-95CA-C5AB0DC85B11");
    BASE64.encode(hasher.finalize())
}

fn random_bytes(len: usize) -> Vec<u8> {
    let mut bytes = vec![0u8; len];
    if getrandom::getrandom(&mut bytes).is_ok() {
        return bytes;
    }
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_nanos())
        .unwrap_or(0);
    let mut state = (now as u64) ^ ((now >> 64) as u64) ^ u64::from(std::process::id());
    for byte in &mut bytes {
        state ^= state << 13;
        state ^= state >> 7;
        state ^= state << 17;
        *byte = state as u8;
    }
    bytes
}

fn websocket_key() -> String {
    BASE64.encode(random_bytes(16))
}

fn mask_key() -> [u8; 4] {
    let bytes = random_bytes(4);
    [bytes[0], bytes[1], bytes[2], bytes[3]]
}

fn validate_upgrade_response(headers: &HeaderMap, expected_accept: &str) -> Result<(), String> {
    let accept = headers
        .get("sec-websocket-accept")
        .and_then(|value| value.to_str().ok())
        .map(str::trim)
        .ok_or_else(|| "TQ websocket response missing Sec-WebSocket-Accept".to_string())?;
    if accept != expected_accept {
        return Err("TQ websocket Sec-WebSocket-Accept mismatch".to_string());
    }
    let upgrade_ok = headers
        .get(UPGRADE)
        .and_then(|value| value.to_str().ok())
        .is_some_and(|value| value.trim().eq_ignore_ascii_case("websocket"));
    if !upgrade_ok {
        return Err("TQ websocket response missing Upgrade: websocket".to_string());
    }
    let connection_ok = headers
        .get(CONNECTION)
        .and_then(|value| value.to_str().ok())
        .is_some_and(|value| {
            value
                .split(',')
                .any(|token| token.trim().eq_ignore_ascii_case("upgrade"))
        });
    if !connection_ok {
        return Err("TQ websocket response missing Connection: Upgrade".to_string());
    }
    Ok(())
}

fn host_header(host: &str, port: u16) -> String {
    let host = bracket_host(host);
    if port == 443 {
        host
    } else {
        format!("{host}:{port}")
    }
}

fn authority_with_port(host: &str, port: u16) -> String {
    format!("{}:{port}", bracket_host(host))
}

fn bracket_host(host: &str) -> String {
    if host.contains(':') && !host.starts_with('[') {
        format!("[{host}]")
    } else {
        host.to_string()
    }
}

fn parse_ws_authority(authority: &str) -> Result<(String, u16), String> {
    if let Some(rest) = authority.strip_prefix('[') {
        let (host, rest) = rest
            .split_once(']')
            .ok_or_else(|| "invalid IPv6 authority".to_string())?;
        let port = match rest.strip_prefix(':') {
            Some(port) => port
                .parse::<u16>()
                .map_err(|error| format!("invalid port: {error}"))?,
            None if rest.is_empty() => 443,
            None => return Err("invalid IPv6 authority suffix".to_string()),
        };
        return Ok((host.to_string(), port));
    }
    let colon_count = authority.bytes().filter(|byte| *byte == b':').count();
    match colon_count {
        0 if !authority.is_empty() => Ok((authority.to_string(), 443)),
        1 => {
            let (host, port) = authority
                .rsplit_once(':')
                .ok_or_else(|| "invalid authority".to_string())?;
            if host.is_empty() {
                return Err("empty host".to_string());
            }
            let port = port
                .parse::<u16>()
                .map_err(|error| format!("invalid port: {error}"))?;
            Ok((host.to_string(), port))
        }
        0 => Err("empty host".to_string()),
        _ => Err("IPv6 hosts must be enclosed in brackets".to_string()),
    }
}

async fn open_tcp(host: &str, port: u16, proxy: Option<&str>) -> Result<TcpStream, String> {
    let Some(proxy) = proxy.map(str::trim).filter(|value| !value.is_empty()) else {
        return TcpStream::connect((host, port))
            .await
            .map_err(|error| format!("tcp connect {host}:{port}: {error}"));
    };
    let (scheme, authority) = proxy.split_once("://").unwrap_or(("http", proxy));
    let (auth, authority) = match authority.rsplit_once('@') {
        Some((userinfo, rest)) => (Some(userinfo), rest),
        None => (None, authority),
    };
    let (proxy_host, proxy_port) = parse_proxy_authority(authority, scheme)?;
    let mut stream = TcpStream::connect((proxy_host.as_str(), proxy_port))
        .await
        .map_err(|error| format!("proxy connect {proxy_host}:{proxy_port}: {error}"))?;
    match scheme.to_ascii_lowercase().as_str() {
        "http" => http_connect(&mut stream, host, port, auth).await?,
        "socks5" | "socks5h" => socks5_connect(&mut stream, host, port).await?,
        other => return Err(format!("unsupported proxy scheme: {other}")),
    }
    Ok(stream)
}

fn parse_proxy_authority(authority: &str, scheme: &str) -> Result<(String, u16), String> {
    let default_port = if scheme.eq_ignore_ascii_case("http") {
        8080
    } else {
        1080
    };
    if let Some(rest) = authority.strip_prefix('[') {
        let (host, rest) = rest
            .split_once(']')
            .ok_or_else(|| "invalid IPv6 proxy authority".to_string())?;
        let port = rest
            .strip_prefix(':')
            .map(|value| value.parse::<u16>())
            .transpose()
            .map_err(|error| format!("invalid proxy port: {error}"))?
            .unwrap_or(default_port);
        return Ok((host.to_string(), port));
    }
    match authority.rsplit_once(':') {
        Some((host, port)) if !host.is_empty() && !port.is_empty() => {
            let port = port
                .parse::<u16>()
                .map_err(|error| format!("invalid proxy port: {error}"))?;
            Ok((host.to_string(), port))
        }
        _ if !authority.is_empty() => Ok((authority.to_string(), default_port)),
        _ => Err("proxy authority is empty".to_string()),
    }
}

async fn http_connect(
    stream: &mut TcpStream,
    host: &str,
    port: u16,
    auth: Option<&str>,
) -> Result<(), String> {
    let authority = authority_with_port(host, port);
    let mut request = format!(
        "CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\nProxy-Connection: keep-alive\r\n"
    );
    if let Some(auth) = auth.filter(|value| !value.is_empty()) {
        request.push_str(&format!(
            "Proxy-Authorization: Basic {}\r\n",
            BASE64.encode(auth.as_bytes())
        ));
    }
    request.push_str("\r\n");
    stream
        .write_all(request.as_bytes())
        .await
        .map_err(|error| format!("proxy CONNECT write: {error}"))?;
    let mut response = Vec::new();
    let mut byte = [0u8; 1];
    loop {
        let read = stream
            .read(&mut byte)
            .await
            .map_err(|error| format!("proxy CONNECT read: {error}"))?;
        if read == 0 {
            return Err("proxy CONNECT response truncated".to_string());
        }
        response.push(byte[0]);
        if response.ends_with(b"\r\n\r\n") {
            break;
        }
        if response.len() > 32 * 1024 {
            return Err("proxy CONNECT response too large".to_string());
        }
    }
    let text = String::from_utf8_lossy(&response);
    let status = text
        .lines()
        .next()
        .and_then(|line| line.split_whitespace().nth(1))
        .and_then(|value| value.parse::<u16>().ok())
        .ok_or_else(|| "proxy CONNECT response missing status".to_string())?;
    if status != 200 {
        return Err(format!("proxy CONNECT rejected with HTTP {status}"));
    }
    Ok(())
}

async fn socks5_connect(stream: &mut TcpStream, host: &str, port: u16) -> Result<(), String> {
    stream
        .write_all(&[0x05, 0x01, 0x00])
        .await
        .map_err(|error| format!("socks5 greeting write: {error}"))?;
    let mut greeting = [0u8; 2];
    stream
        .read_exact(&mut greeting)
        .await
        .map_err(|error| format!("socks5 greeting read: {error}"))?;
    if greeting != [0x05, 0x00] {
        return Err(format!("socks5 proxy rejected methods: {greeting:?}"));
    }
    let host_bytes = host.as_bytes();
    if host_bytes.len() > u8::MAX as usize {
        return Err("socks5 target host is too long".to_string());
    }
    let mut request = Vec::with_capacity(7 + host_bytes.len());
    request.extend_from_slice(&[0x05, 0x01, 0x00, 0x03, host_bytes.len() as u8]);
    request.extend_from_slice(host_bytes);
    request.extend_from_slice(&port.to_be_bytes());
    stream
        .write_all(&request)
        .await
        .map_err(|error| format!("socks5 connect write: {error}"))?;
    let mut reply = [0u8; 4];
    stream
        .read_exact(&mut reply)
        .await
        .map_err(|error| format!("socks5 connect read: {error}"))?;
    if reply[0] != 0x05 || reply[1] != 0x00 || reply[2] != 0x00 {
        return Err(format!("socks5 connect rejected: {reply:?}"));
    }
    let address_len = match reply[3] {
        0x01 => 4,
        0x03 => {
            let mut len = [0u8; 1];
            stream
                .read_exact(&mut len)
                .await
                .map_err(|error| format!("socks5 address length read: {error}"))?;
            len[0] as usize
        }
        0x04 => 16,
        other => return Err(format!("socks5 unknown address type: {other}")),
    };
    let mut address = vec![0u8; address_len + 2];
    stream
        .read_exact(&mut address)
        .await
        .map_err(|error| format!("socks5 address read: {error}"))?;
    Ok(())
}

async fn read_http_response<S: AsyncRead + Unpin>(
    stream: &mut S,
) -> Result<(u16, HeaderMap), String> {
    // Read byte-by-byte so no bytes from the first WebSocket frame are lost
    // when the 101 response and the first frame share a TLS record.
    let mut bytes = Vec::new();
    let mut byte = [0u8; 1];
    let end = loop {
        let read = stream
            .read(&mut byte)
            .await
            .map_err(|error| format!("ws response read: {error}"))?;
        if read == 0 {
            return Err("TQ websocket response truncated".to_string());
        }
        bytes.push(byte[0]);
        if bytes.ends_with(b"\r\n\r\n") {
            break bytes.len() - 4;
        }
        if bytes.len() > 64 * 1024 {
            return Err("TQ websocket response headers too large".to_string());
        }
    };
    let text = String::from_utf8_lossy(&bytes[..end]);
    let mut lines = text.split("\r\n");
    let status = lines
        .next()
        .and_then(|line| line.split_whitespace().nth(1))
        .and_then(|value| value.parse::<u16>().ok())
        .ok_or_else(|| "TQ websocket response missing status".to_string())?;
    let mut headers = HeaderMap::new();
    for line in lines {
        if let Some((name, value)) = line.split_once(':') {
            let name = http::HeaderName::from_bytes(name.trim().as_bytes())
                .map_err(|error| error.to_string())?;
            let value = HeaderValue::from_str(value.trim()).map_err(|error| error.to_string())?;
            headers.append(name, value);
        }
    }
    Ok((status, headers))
}

async fn read_frame<S: AsyncRead + Unpin>(
    stream: &mut S,
) -> Result<(bool, bool, u8, Vec<u8>), String> {
    let mut head = [0u8; 2];
    stream
        .read_exact(&mut head)
        .await
        .map_err(|error| format!("ws read header: {error}"))?;
    let fin = head[0] & 0x80 != 0;
    let rsv1 = head[0] & 0x40 != 0;
    let rsv2_3 = head[0] & 0x30;
    let opcode = head[0] & 0x0F;
    let masked = head[1] & 0x80 != 0;
    let length = (head[1] & 0x7F) as usize;
    if rsv2_3 != 0 {
        return Err("ws frame sets reserved RSV2/RSV3 bits".to_string());
    }
    if masked {
        return Err("ws server frame must not be masked".to_string());
    }
    let length = match length {
        126 => {
            let mut bytes = [0u8; 2];
            stream
                .read_exact(&mut bytes)
                .await
                .map_err(|error| format!("ws read length: {error}"))?;
            u16::from_be_bytes(bytes) as usize
        }
        127 => {
            let mut bytes = [0u8; 8];
            stream
                .read_exact(&mut bytes)
                .await
                .map_err(|error| format!("ws read length: {error}"))?;
            let value = u64::from_be_bytes(bytes);
            if value & (1u64 << 63) != 0 {
                return Err("ws frame length has high bit set".to_string());
            }
            usize::try_from(value).map_err(|_| "ws message length overflow".to_string())?
        }
        value => value,
    };
    if length > MAX_MESSAGE {
        return Err("ws message too large".to_string());
    }
    if opcode >= 0x8 && (!fin || length > 125) {
        return Err("ws control frame must be final and <= 125 bytes".to_string());
    }
    if !matches!(opcode, 0x0..=0x2 | 0x8..=0xA) {
        return Err(format!("ws unsupported opcode 0x{opcode:02x}"));
    }
    let mut payload = vec![0u8; length];
    stream
        .read_exact(&mut payload)
        .await
        .map_err(|error| format!("ws read payload: {error}"))?;
    Ok((fin, rsv1, opcode, payload))
}

async fn send_frame<W: AsyncWrite + Unpin>(
    stream: &mut W,
    opcode: u8,
    payload: &[u8],
    rsv1: bool,
) -> Result<(), String> {
    let mut frame = Vec::with_capacity(payload.len() + 14);
    frame.push(0x80 | if rsv1 { 0x40 } else { 0 } | opcode);
    let mask = mask_key();
    if payload.len() < 126 {
        frame.push(0x80 | payload.len() as u8);
    } else if payload.len() <= u16::MAX as usize {
        frame.push(0x80 | 126);
        frame.extend_from_slice(&(payload.len() as u16).to_be_bytes());
    } else {
        frame.push(0x80 | 127);
        frame.extend_from_slice(&(payload.len() as u64).to_be_bytes());
    }
    frame.extend_from_slice(&mask);
    for (index, byte) in payload.iter().enumerate() {
        frame.push(byte ^ mask[index % 4]);
    }
    stream
        .write_all(&frame)
        .await
        .map_err(|error| format!("ws write: {error}"))
}

#[cfg(test)]
mod tests {
    use super::*;
    use tokio::net::TcpListener;

    #[test]
    fn websocket_accept_matches_rfc_example() {
        assert_eq!(
            websocket_accept("dGhlIHNhbXBsZSBub25jZQ=="),
            "s3pPLMBiTxaQ9kYGzzhZRbK+xOo="
        );
    }

    #[test]
    fn websocket_key_is_random_base64() {
        let a = websocket_key();
        let b = websocket_key();
        assert_ne!(a, b);
        assert_eq!(BASE64.decode(a).expect("base64").len(), 16);
    }

    #[test]
    fn parses_ws_url_authorities() {
        assert_eq!(
            parse_ws_authority("example.com").expect("host"),
            ("example.com".to_string(), 443)
        );
        assert_eq!(
            parse_ws_authority("example.com:8443").expect("port"),
            ("example.com".to_string(), 8443)
        );
        assert_eq!(
            parse_ws_authority("[::1]:9443").expect("ipv6"),
            ("::1".to_string(), 9443)
        );
        assert!(parse_ws_authority("::1").is_err());
        assert!(parse_ws_authority("").is_err());
    }

    #[test]
    fn validates_upgrade_response_headers() {
        let mut headers = HeaderMap::new();
        headers.insert(UPGRADE, HeaderValue::from_static("websocket"));
        headers.insert(CONNECTION, HeaderValue::from_static("keep-alive, Upgrade"));
        headers.insert("sec-websocket-accept", HeaderValue::from_static("expected"));
        validate_upgrade_response(&headers, "expected").expect("valid");
        assert!(validate_upgrade_response(&headers, "other").is_err());
        let empty = HeaderMap::new();
        assert!(validate_upgrade_response(&empty, "expected").is_err());
        headers.remove(CONNECTION);
        assert!(validate_upgrade_response(&headers, "expected").is_err());
    }

    #[test]
    fn proxy_authority_parsing_defaults_and_ipv6() {
        assert_eq!(
            parse_proxy_authority("127.0.0.1:1080", "http").expect("http"),
            ("127.0.0.1".to_string(), 1080)
        );
        assert_eq!(
            parse_proxy_authority("proxy.local", "socks5").expect("socks default"),
            ("proxy.local".to_string(), 1080)
        );
        assert_eq!(
            parse_proxy_authority("[::1]:1090", "socks5").expect("ipv6"),
            ("::1".to_string(), 1090)
        );
        assert!(parse_proxy_authority("", "http").is_err());
    }

    #[tokio::test]
    async fn http_connect_tunnel_handshake() {
        let listener = TcpListener::bind(("127.0.0.1", 0)).await.expect("bind");
        let addr = listener.local_addr().expect("addr");
        let server = tokio::spawn(async move {
            let (mut stream, _) = listener.accept().await.expect("accept");
            let mut request = vec![0u8; 4096];
            let read = stream.read(&mut request).await.expect("read connect");
            let request = String::from_utf8_lossy(&request[..read]);
            assert!(request.starts_with("CONNECT example.com:443 HTTP/1.1\r\n"));
            assert!(request.contains("Proxy-Authorization: Basic dXNlcjpwYXNz"));
            stream
                .write_all(b"HTTP/1.1 200 Connection Established\r\n\r\n")
                .await
                .expect("write connect response");
            stream.write_all(b"tunnel").await.expect("write marker");
        });

        let proxy = format!("http://user:pass@{addr}");
        let mut client = open_tcp("example.com", 443, Some(&proxy))
            .await
            .expect("open through http proxy");
        let mut marker = [0u8; 6];
        client.read_exact(&mut marker).await.expect("read marker");
        assert_eq!(&marker, b"tunnel");
        server.await.expect("server");
    }

    #[tokio::test]
    async fn http_connect_rejection_is_reported() {
        let listener = TcpListener::bind(("127.0.0.1", 0)).await.expect("bind");
        let addr = listener.local_addr().expect("addr");
        let server = tokio::spawn(async move {
            let (mut stream, _) = listener.accept().await.expect("accept");
            let mut request = vec![0u8; 4096];
            let _ = stream.read(&mut request).await.expect("read connect");
            stream
                .write_all(b"HTTP/1.1 403 Forbidden\r\n\r\n")
                .await
                .expect("write rejection");
        });

        let proxy = format!("http://{addr}");
        let error = open_tcp("example.com", 443, Some(&proxy))
            .await
            .expect_err("proxy rejection");
        assert!(error.contains("HTTP 403"), "{error}");
        server.await.expect("server");
    }

    #[tokio::test]
    async fn socks5_connect_tunnel_handshake() {
        let listener = TcpListener::bind(("127.0.0.1", 0)).await.expect("bind");
        let addr = listener.local_addr().expect("addr");
        let server = tokio::spawn(async move {
            let (mut stream, _) = listener.accept().await.expect("accept");
            let mut greeting = [0u8; 3];
            stream.read_exact(&mut greeting).await.expect("greeting");
            assert_eq!(greeting, [0x05, 0x01, 0x00]);
            stream.write_all(&[0x05, 0x00]).await.expect("methods");

            let mut header = [0u8; 5];
            stream
                .read_exact(&mut header)
                .await
                .expect("request header");
            assert_eq!(&header[..4], &[0x05, 0x01, 0x00, 0x03]);
            let host_len = header[4] as usize;
            assert_eq!(host_len, "example.com".len());
            let mut host_and_port = vec![0u8; host_len + 2];
            stream.read_exact(&mut host_and_port).await.expect("target");
            assert_eq!(&host_and_port[..host_len], b"example.com");
            assert_eq!(&host_and_port[host_len..], &443u16.to_be_bytes());

            stream
                .write_all(&[0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0, 0])
                .await
                .expect("connect reply");
            stream.write_all(b"socks").await.expect("write marker");
        });

        let proxy = format!("socks5://{addr}");
        let mut client = open_tcp("example.com", 443, Some(&proxy))
            .await
            .expect("open through socks proxy");
        let mut marker = [0u8; 5];
        client.read_exact(&mut marker).await.expect("read marker");
        assert_eq!(&marker, b"socks");
        server.await.expect("server");
    }
}
