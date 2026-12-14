use std::sync::Arc;
use std::time::{SystemTime, UNIX_EPOCH};

use base64::Engine;
use base64::engine::general_purpose::STANDARD as BASE64;
use http::header::{CONNECTION, HOST, UPGRADE};
use http::{HeaderMap, HeaderValue};
use rustls::RootCertStore;
use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt};
use tokio::net::TcpStream;
use tokio_rustls::TlsConnector;
use tokio_rustls::rustls::{ClientConfig, pki_types::ServerName};
use ws_pmd::{
    ClientConfig as PmdClientConfig, ClientOffer, DecompressedLimit, EncoderConfig, PmdComposition,
};

const MAX_MESSAGE: usize = 16 * 1024 * 1024;

trait TqStream: AsyncRead + AsyncWrite + Unpin + Send {}
impl<T: AsyncRead + AsyncWrite + Unpin + Send> TqStream for T {}

#[cfg(test)]
static TEST_PLAIN: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);

/// Keeps plain-TCP test transport enabled while at least one test guard is
/// alive, so concurrent unit tests cannot disable each other's mock server.
#[cfg(test)]
pub(crate) struct TestPlain;

#[cfg(test)]
impl TestPlain {
    pub(crate) fn enable() -> Self {
        TEST_PLAIN.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
        Self
    }
}

#[cfg(test)]
impl Drop for TestPlain {
    fn drop(&mut self) {
        TEST_PLAIN.fetch_sub(1, std::sync::atomic::Ordering::SeqCst);
    }
}

#[allow(deprecated)]
fn install_rustls_provider() {
    let _ = rustls::crypto::ring::default_provider().install_default();
}

pub struct TqWs {
    stream: Box<dyn TqStream>,
    decoder: ws_pmd::Decoder,
    encoder: ws_pmd::Encoder,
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
        let tcp = open_tcp(host, port, proxy).await?;
        tcp.set_nodelay(true).ok();
        #[cfg(test)]
        if TEST_PLAIN.load(std::sync::atomic::Ordering::SeqCst) > 0 {
            let stream: Box<dyn TqStream> = Box::new(tcp);
            return Self::handshake_http(stream, host, path, authorization).await;
        }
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
        let stream: Box<dyn TqStream> = Box::new(stream);
        Self::handshake_http(stream, host, path, authorization).await
    }

    async fn handshake_http(
        mut stream: Box<dyn TqStream>,
        host: &str,
        path: &str,
        authorization: Option<&str>,
    ) -> Result<Self, String> {
        let key = websocket_key();
        let mut headers = HeaderMap::new();
        headers.insert(
            HOST,
            HeaderValue::from_str(host).map_err(|error| error.to_string())?,
        );
        headers.insert(UPGRADE, HeaderValue::from_static("websocket"));
        headers.insert(CONNECTION, HeaderValue::from_static("Upgrade"));
        headers.insert(
            "Sec-WebSocket-Key",
            HeaderValue::from_str(&key).map_err(|error| error.to_string())?,
        );
        headers.insert("Sec-WebSocket-Version", HeaderValue::from_static("13"));
        headers.insert("User-Agent", HeaderValue::from_static("tqsdk-gw-rs/0.5.1"));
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
        let negotiated = handshake
            .finish(&response_headers, PmdComposition::Compatible)
            .map_err(|error| format!("pmd negotiation: {error}"))?
            .ok_or_else(|| "TQ server did not negotiate permessage-deflate".to_string())?;
        let (encoder, decoder) = negotiated.into_codecs(EncoderConfig::default());
        Ok(Self {
            stream,
            decoder,
            encoder,
        })
    }

    pub async fn connect_url(url: &str, authorization: Option<&str>) -> Result<Self, String> {
        let Some(rest) = url.strip_prefix("wss://") else {
            return Err(format!("only wss:// is supported: {url}"));
        };
        let (authority, path) = rest.split_once('/').unwrap_or((rest, ""));
        let (host, port) = authority
            .rsplit_once(':')
            .map(|(host, port)| {
                port.parse::<u16>()
                    .map(|port| (host.to_string(), port))
                    .map_err(|error| format!("invalid port in {url}: {error}"))
            })
            .unwrap_or_else(|| Ok((authority.to_string(), 443)))?;
        Self::connect(&host, port, &format!("/{path}"), authorization).await
    }

    pub async fn send_request(
        &mut self,
        request: &crate::tq_protocol::TqRequest,
    ) -> Result<(), String> {
        let value = request.to_value().map_err(|error| error.to_string())?;
        self.send_json(&value).await
    }

    pub async fn send_json(&mut self, value: &serde_json::Value) -> Result<(), String> {
        let text = serde_json::to_string(value).map_err(|error| error.to_string())?;
        let prepared = self
            .encoder
            .prepare_message(text.as_bytes())
            .map_err(|error| format!("pmd encode: {error}"))?;
        let payload = prepared.as_bytes().to_vec();
        let _ = prepared.commit();
        self.send_frame(0x1, &payload, true).await
    }

    pub async fn recv_message(&mut self) -> Result<crate::tq_protocol::TqMessage, String> {
        let value = self.recv_json().await?;
        serde_json::from_value(value).map_err(|error| format!("TQ message decode: {error}"))
    }

    pub async fn recv_json(&mut self) -> Result<serde_json::Value, String> {
        let mut fragments: Option<(bool, Vec<u8>)> = None;
        loop {
            let (fin, rsv1, opcode, payload) = read_frame(&mut self.stream).await?;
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
                    return Err(format!("TQ websocket closed code={code} reason={reason}"));
                }
                0x9 => {
                    self.send_control_frame(0xA, &payload).await?;
                }
                0xA => {}
                0x1 | 0x2 => {
                    if fragments.is_some() {
                        return Err("TQ websocket interleaved data frame".to_string());
                    }
                    if fin {
                        let bytes = self.decode_payload(rsv1, &payload, true)?;
                        return serde_json::from_slice(&bytes)
                            .map_err(|error| format!("TQ json decode: {error}"));
                    }
                    fragments = Some((rsv1, payload));
                }
                0x0 => {
                    let Some((compressed, mut buffer)) = fragments.take() else {
                        return Err("TQ websocket continuation without fragment".to_string());
                    };
                    buffer.extend_from_slice(&payload);
                    if buffer.len() > MAX_MESSAGE {
                        return Err("TQ websocket message too large".to_string());
                    }
                    if fin {
                        let bytes = self.decode_payload(compressed, &buffer, true)?;
                        return serde_json::from_slice(&bytes)
                            .map_err(|error| format!("TQ json decode: {error}"));
                    }
                    fragments = Some((compressed, buffer));
                }
                _ => {}
            }
        }
    }

    fn decode_payload(
        &mut self,
        compressed: bool,
        payload: &[u8],
        fin: bool,
    ) -> Result<Vec<u8>, String> {
        if compressed {
            match self
                .decoder
                .decompress(payload, fin, DecompressedLimit::bytes(MAX_MESSAGE))
            {
                Ok(bytes) => Ok(bytes),
                Err(error) => {
                    tracing::warn!(
                        len = payload.len(),
                        head = ?&payload[..payload.len().min(8)],
                        %error,
                        "TQ PMD decode failed; treating payload as plain"
                    );
                    Ok(payload.to_vec())
                }
            }
        } else {
            Ok(payload.to_vec())
        }
    }

    async fn send_frame(&mut self, opcode: u8, payload: &[u8], rsv1: bool) -> Result<(), String> {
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
        self.stream
            .write_all(&frame)
            .await
            .map_err(|error| format!("ws write: {error}"))
    }

    async fn send_control_frame(&mut self, opcode: u8, payload: &[u8]) -> Result<(), String> {
        self.send_frame(opcode, payload, false).await
    }
}

async fn open_tcp(host: &str, port: u16, proxy: Option<&str>) -> Result<TcpStream, String> {
    let Some(proxy) = proxy.map(str::trim).filter(|value| !value.is_empty()) else {
        return TcpStream::connect((host, port))
            .await
            .map_err(|error| format!("tcp connect {host}:{port}: {error}"));
    };
    let (scheme, authority) = proxy.split_once("://").unwrap_or(("http", proxy));
    let (proxy_host, proxy_port) = parse_proxy_authority(authority, scheme)?;
    let mut stream = TcpStream::connect((proxy_host.as_str(), proxy_port))
        .await
        .map_err(|error| format!("proxy connect {proxy_host}:{proxy_port}: {error}"))?;
    match scheme.to_ascii_lowercase().as_str() {
        "http" => http_connect(&mut stream, host, port).await?,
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

async fn http_connect(stream: &mut TcpStream, host: &str, port: u16) -> Result<(), String> {
    let authority = format!("{host}:{port}");
    let request = format!(
        "CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\nProxy-Connection: keep-alive\r\n\r\n"
    );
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
    if reply[0] != 0x05 || reply[1] != 0x00 {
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
    let opcode = head[0] & 0x0F;
    let masked = head[1] & 0x80 != 0;
    let length = (head[1] & 0x7F) as usize;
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
            usize::try_from(u64::from_be_bytes(bytes))
                .map_err(|_| "ws message length overflow".to_string())?
        }
        value => value,
    };
    if length > MAX_MESSAGE {
        return Err("ws message too large".to_string());
    }
    let mask = if masked {
        let mut bytes = [0u8; 4];
        stream
            .read_exact(&mut bytes)
            .await
            .map_err(|error| format!("ws read mask: {error}"))?;
        Some(bytes)
    } else {
        None
    };
    let mut payload = vec![0u8; length];
    stream
        .read_exact(&mut payload)
        .await
        .map_err(|error| format!("ws read payload: {error}"))?;
    if let Some(mask) = mask {
        for (index, byte) in payload.iter_mut().enumerate() {
            *byte ^= mask[index % 4];
        }
    }
    Ok((fin, rsv1, opcode, payload))
}

fn websocket_key() -> String {
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_nanos())
        .unwrap_or(0);
    let mut bytes = [0u8; 16];
    bytes[..8].copy_from_slice(&(now as u64).to_be_bytes());
    bytes[8..].copy_from_slice(&((now >> 64) as u64 ^ u64::from(std::process::id())).to_be_bytes());
    BASE64.encode(bytes)
}

fn mask_key() -> [u8; 4] {
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_nanos())
        .unwrap_or(0);
    (now as u32).to_be_bytes()
}

#[cfg(test)]
mod tests {
    use super::*;
    use tokio::net::TcpListener;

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
            stream
                .write_all(b"HTTP/1.1 200 Connection Established\r\n\r\n")
                .await
                .expect("write connect response");
            stream.write_all(b"tunnel").await.expect("write marker");
        });

        let proxy = format!("http://{addr}");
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
