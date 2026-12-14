use std::path::PathBuf;
use std::sync::Arc;
use std::time::Duration;

use serde_json::Value;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tqsdk_ipc::TlsOptions;

use crate::model::{AgentGatewayStatus, AgentInfo, DeleteGatewayResponse, ManagedGatewaySpec};
use crate::runtime::validate_gateway_id;

#[derive(Clone)]
enum ClientTransport {
    Uds(PathBuf),
    Http { base: String, agent: ureq::Agent },
}

#[derive(Clone)]
pub struct AgentClient {
    transport: ClientTransport,
    token: String,
}

impl AgentClient {
    pub fn new_uds(socket: impl Into<PathBuf>, token: impl Into<String>) -> Self {
        Self {
            transport: ClientTransport::Uds(socket.into()),
            token: token.into(),
        }
    }

    pub fn new_http(
        base_url: impl Into<String>,
        token: impl Into<String>,
        tls: Option<&TlsOptions>,
    ) -> Result<Self, String> {
        let mut builder = ureq::AgentBuilder::new()
            .timeout_connect(Duration::from_secs(3))
            .timeout_read(Duration::from_secs(10))
            .timeout_write(Duration::from_secs(5));
        if let Some(tls) = tls {
            let config = tls.client_config().map_err(|error| error.to_string())?;
            builder = builder.tls_config(Arc::new(config));
        }
        let base = base_url.into().trim_end_matches('/').to_string();
        if base.is_empty() {
            return Err("agent URL must not be empty".to_string());
        }
        Ok(Self {
            transport: ClientTransport::Http {
                base,
                agent: builder.build(),
            },
            token: token.into(),
        })
    }

    async fn request(
        &self,
        method: &str,
        path: &str,
        body: Option<&Value>,
    ) -> Result<Value, String> {
        match &self.transport {
            ClientTransport::Uds(socket) => self.request_uds(socket, method, path, body).await,
            ClientTransport::Http { base, agent } => {
                let agent = agent.clone();
                let url = format!("{base}{path}");
                let method = method.to_string();
                let token = self.token.clone();
                let body_text = match body {
                    Some(value) => Some(
                        serde_json::to_string(value)
                            .map_err(|error| format!("serialize agent request: {error}"))?,
                    ),
                    None => None,
                };
                tokio::task::spawn_blocking(move || {
                    http_request(&agent, &method, &url, &token, body_text.as_deref())
                })
                .await
                .map_err(|error| format!("agent request task failed: {error}"))?
            }
        }
    }

    async fn request_uds(
        &self,
        socket: &PathBuf,
        method: &str,
        path: &str,
        body: Option<&Value>,
    ) -> Result<Value, String> {
        let payload = match body {
            Some(value) => serde_json::to_vec(value)
                .map_err(|error| format!("serialize agent request: {error}"))?,
            None => Vec::new(),
        };
        let mut request =
            format!("{method} {path} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n");
        if !self.token.is_empty() {
            request.push_str(&format!("x-tqsdk-agent-token: {}\r\n", self.token));
        }
        if body.is_some() {
            request.push_str("Content-Type: application/json\r\n");
            request.push_str(&format!("Content-Length: {}\r\n", payload.len()));
        }
        request.push_str("\r\n");
        let mut stream = tokio::time::timeout(Duration::from_secs(5), {
            tokio::net::UnixStream::connect(socket)
        })
        .await
        .map_err(|_| "agent UDS connect timeout".to_string())?
        .map_err(|error| format!("agent UDS connect {}: {error}", socket.display()))?;
        stream
            .write_all(request.as_bytes())
            .await
            .map_err(|error| format!("agent UDS write request: {error}"))?;
        if !payload.is_empty() {
            stream
                .write_all(&payload)
                .await
                .map_err(|error| format!("agent UDS write body: {error}"))?;
        }
        let mut raw = Vec::new();
        tokio::time::timeout(Duration::from_secs(10), stream.read_to_end(&mut raw))
            .await
            .map_err(|_| "agent UDS read timeout".to_string())?
            .map_err(|error| format!("agent UDS read response: {error}"))?;
        parse_http_response(&raw)
    }

    pub async fn healthz(&self) -> Result<Value, String> {
        self.request("GET", "/healthz", None).await
    }

    pub async fn info(&self) -> Result<AgentInfo, String> {
        let value = self.request("GET", "/v1/info", None).await?;
        serde_json::from_value(value).map_err(|error| format!("decode agent info: {error}"))
    }

    pub async fn list_gateways(&self) -> Result<Vec<AgentGatewayStatus>, String> {
        let value = self.request("GET", "/v1/gateways", None).await?;
        let list = value
            .get("gateways")
            .cloned()
            .unwrap_or(Value::Array(Vec::new()));
        serde_json::from_value(list).map_err(|error| format!("decode agent gateways: {error}"))
    }

    pub async fn gateway(&self, id: &str) -> Result<AgentGatewayStatus, String> {
        validate_gateway_id(id)?;
        let value = self
            .request("GET", &format!("/v1/gateways/{id}"), None)
            .await?;
        serde_json::from_value(value).map_err(|error| format!("decode agent gateway: {error}"))
    }

    pub async fn put_gateway(
        &self,
        spec: &ManagedGatewaySpec,
    ) -> Result<AgentGatewayStatus, String> {
        validate_gateway_id(&spec.id)?;
        let body = serde_json::to_value(spec)
            .map_err(|error| format!("serialize gateway spec: {error}"))?;
        let value = self
            .request("PUT", &format!("/v1/gateways/{}", spec.id), Some(&body))
            .await?;
        serde_json::from_value(value).map_err(|error| format!("decode agent gateway: {error}"))
    }

    pub async fn restart_gateway(&self, id: &str) -> Result<AgentGatewayStatus, String> {
        validate_gateway_id(id)?;
        let value = self
            .request("POST", &format!("/v1/gateways/{id}/restart"), None)
            .await?;
        serde_json::from_value(value).map_err(|error| format!("decode agent gateway: {error}"))
    }

    pub async fn delete_gateway(&self, id: &str) -> Result<DeleteGatewayResponse, String> {
        validate_gateway_id(id)?;
        let value = self
            .request("DELETE", &format!("/v1/gateways/{id}"), None)
            .await?;
        serde_json::from_value(value).map_err(|error| format!("decode delete response: {error}"))
    }
}

fn http_request(
    agent: &ureq::Agent,
    method: &str,
    url: &str,
    token: &str,
    body: Option<&str>,
) -> Result<Value, String> {
    let mut request = agent.request(method, url);
    if !token.is_empty() {
        request = request.set("x-tqsdk-agent-token", token);
    }
    let result = if let Some(body) = body {
        request
            .set("Content-Type", "application/json")
            .send_string(body)
    } else {
        request.call()
    };
    let response = match result {
        Ok(response) => response,
        Err(ureq::Error::Status(code, response)) => {
            let text = response.into_string().unwrap_or_default();
            return Err(format!("agent HTTP {code}: {text}"));
        }
        Err(error) => return Err(format!("agent request failed: {error}")),
    };
    let text = response
        .into_string()
        .map_err(|error| format!("read agent response: {error}"))?;
    if text.trim().is_empty() {
        return Ok(serde_json::json!({}));
    }
    serde_json::from_str(&text).map_err(|error| format!("decode agent JSON: {error}"))
}

fn parse_http_response(raw: &[u8]) -> Result<Value, String> {
    let text = String::from_utf8_lossy(raw);
    let (head, body) = text
        .split_once("\r\n\r\n")
        .ok_or_else(|| "invalid agent HTTP response".to_string())?;
    let status = head
        .lines()
        .next()
        .and_then(|line| line.split_whitespace().nth(1))
        .and_then(|value| value.parse::<u16>().ok())
        .ok_or_else(|| "invalid agent HTTP status".to_string())?;
    let chunked = head.lines().any(|line| {
        line.to_ascii_lowercase().starts_with("transfer-encoding:")
            && line.to_ascii_lowercase().contains("chunked")
    });
    let body = if chunked {
        decode_chunked(body)?
    } else {
        body.to_string()
    };
    if !(200..300).contains(&status) {
        return Err(format!("agent HTTP {status}: {body}"));
    }
    if body.trim().is_empty() {
        return Ok(serde_json::json!({}));
    }
    serde_json::from_str(&body).map_err(|error| format!("decode agent JSON: {error}"))
}

fn decode_chunked(mut text: &str) -> Result<String, String> {
    let mut out = String::new();
    loop {
        let Some((size_line, rest)) = text.split_once("\r\n") else {
            return Err("invalid chunked agent response".to_string());
        };
        let size = usize::from_str_radix(size_line.split(';').next().unwrap_or("").trim(), 16)
            .map_err(|_| "invalid chunk size in agent response".to_string())?;
        if size == 0 {
            break;
        }
        if rest.len() < size {
            return Err("truncated agent chunk".to_string());
        }
        out.push_str(&rest[..size]);
        text = rest
            .get(size..)
            .and_then(|value| value.strip_prefix("\r\n"))
            .unwrap_or("");
    }
    Ok(out)
}
