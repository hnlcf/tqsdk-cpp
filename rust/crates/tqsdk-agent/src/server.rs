use std::net::SocketAddr;
use std::sync::Arc;
use std::time::Duration;

use axum::body::Body;
use axum::extract::{DefaultBodyLimit, Path as AxumPath, Request, State};
use axum::http::{StatusCode, header};
use axum::middleware::{self, Next};
use axum::response::{IntoResponse, Response};
use axum::routing::{get, post};
use axum::{Json, Router};
use serde_json::{Value, json};
use tokio::net::{TcpListener, TcpStream};
use tokio_rustls::TlsAcceptor;
use tower_http::trace::TraceLayer;

use crate::config::AgentTransport;
use crate::model::ManagedGatewaySpec;
use crate::runtime::AgentRuntime;

#[derive(Clone)]
struct ServerState {
    runtime: Arc<AgentRuntime>,
}

type ApiResponse = (StatusCode, Json<Value>);

pub async fn serve_agent<F>(runtime: Arc<AgentRuntime>, shutdown: F) -> Result<(), String>
where
    F: Future<Output = ()> + Send + 'static,
{
    let config = runtime.config.clone();
    let state = ServerState { runtime };
    let router = Router::new()
        .route("/healthz", get(healthz))
        .route("/metrics", get(metrics))
        .route("/v1/info", get(info))
        .route("/v1/gateways", get(list_gateways))
        .route(
            "/v1/gateways/{id}",
            get(get_gateway).put(put_gateway).delete(delete_gateway),
        )
        .route("/v1/gateways/{id}/restart", post(restart_gateway))
        .fallback(fallback)
        .layer(DefaultBodyLimit::max(512 * 1024))
        .layer(TraceLayer::new_for_http())
        .layer(middleware::from_fn_with_state(state.clone(), require_token))
        .with_state(state);

    match &config.transport {
        AgentTransport::Uds(socket) => {
            if let Some(parent) = socket.parent()
                && !parent.as_os_str().is_empty()
            {
                std::fs::create_dir_all(parent)
                    .map_err(|error| format!("create agent socket dir: {error}"))?;
                #[cfg(unix)]
                {
                    use std::os::unix::fs::PermissionsExt;
                    let _ =
                        std::fs::set_permissions(parent, std::fs::Permissions::from_mode(0o700));
                }
            }
            let _ = std::fs::remove_file(socket);
            let listener = tokio::net::UnixListener::bind(socket)
                .map_err(|error| format!("bind agent socket {}: {error}", socket.display()))?;
            #[cfg(unix)]
            {
                use std::os::unix::fs::PermissionsExt;
                std::fs::set_permissions(socket, std::fs::Permissions::from_mode(0o600))
                    .map_err(|error| format!("chmod agent socket: {error}"))?;
            }
            tracing::info!(socket = %socket.display(), agent = %config.id, "tqsdk-agent listening on UDS");
            axum::serve(listener, router)
                .with_graceful_shutdown(shutdown)
                .await
                .map_err(|error| format!("agent server: {error}"))?;
            let _ = std::fs::remove_file(socket);
        }
        AgentTransport::Tcp(bind) => {
            let listener = TcpListener::bind(bind)
                .await
                .map_err(|error| format!("bind agent tcp {bind}: {error}"))?;
            let addr = listener
                .local_addr()
                .map_err(|error| format!("agent local_addr: {error}"))?;
            if let Some(tls) = &config.tls {
                let tls_config = tls.server_config().map_err(|error| error.to_string())?;
                let acceptor = TlsAcceptor::from(Arc::new(tls_config));
                let tls_listener = TlsListener {
                    listener,
                    acceptor,
                    local: addr,
                };
                tracing::info!(%addr, agent = %config.id, "tqsdk-agent listening on mTLS TCP");
                axum::serve(tls_listener, router)
                    .with_graceful_shutdown(shutdown)
                    .await
                    .map_err(|error| format!("agent TLS server: {error}"))?;
            } else {
                tracing::info!(%addr, agent = %config.id, "tqsdk-agent listening on TCP");
                axum::serve(listener, router)
                    .with_graceful_shutdown(shutdown)
                    .await
                    .map_err(|error| format!("agent server: {error}"))?;
            }
        }
    }
    Ok(())
}

struct TlsListener {
    listener: TcpListener,
    acceptor: TlsAcceptor,
    local: SocketAddr,
}

impl axum::serve::Listener for TlsListener {
    type Io = tokio_rustls::server::TlsStream<TcpStream>;
    type Addr = SocketAddr;

    async fn accept(&mut self) -> (Self::Io, Self::Addr) {
        loop {
            match self.listener.accept().await {
                Ok((stream, _peer)) => match self.acceptor.accept(stream).await {
                    Ok(tls) => return (tls, self.local),
                    Err(error) => {
                        tracing::warn!(%error, "agent TLS handshake failed");
                        continue;
                    }
                },
                Err(error) => {
                    tracing::warn!(%error, "agent TCP accept failed");
                    tokio::time::sleep(Duration::from_millis(50)).await;
                }
            }
        }
    }

    fn local_addr(&self) -> std::io::Result<Self::Addr> {
        Ok(self.local)
    }
}

fn constant_time_eq(left: &[u8], right: &[u8]) -> bool {
    let mut diff = left.len() ^ right.len();
    let length = left.len().max(right.len());
    for index in 0..length {
        let a = left.get(index).copied().unwrap_or(0);
        let b = right.get(index).copied().unwrap_or(0);
        diff |= (a ^ b) as usize;
    }
    diff == 0
}

async fn require_token(State(state): State<ServerState>, request: Request, next: Next) -> Response {
    if request.uri().path() == "/healthz" {
        return next.run(request).await;
    }
    let expected = if let Some(path) = &state.runtime.config.token_file {
        std::fs::read_to_string(path)
            .map(|text| text.trim().to_string())
            .unwrap_or_default()
    } else {
        state.runtime.config.token.clone()
    };
    if state.runtime.config.token_file.is_none() && expected.is_empty() {
        return next.run(request).await;
    }
    let supplied = request
        .headers()
        .get("x-tqsdk-agent-token")
        .and_then(|value| value.to_str().ok())
        .or_else(|| {
            request
                .headers()
                .get(header::AUTHORIZATION)
                .and_then(|value| value.to_str().ok())
                .and_then(|value| value.strip_prefix("Bearer "))
        });
    let allowed =
        supplied.is_some_and(|token| constant_time_eq(token.as_bytes(), expected.as_bytes()));
    if allowed {
        next.run(request).await
    } else {
        tracing::warn!(path = %request.uri().path(), "agent auth rejected");
        (
            StatusCode::UNAUTHORIZED,
            Json(json!({"error": "unauthorized"})),
        )
            .into_response()
    }
}

async fn metrics(State(state): State<ServerState>) -> Response {
    let info = state.runtime.info();
    let statuses = state.runtime.statuses();
    let mut out = String::new();
    out.push_str("# HELP tqsdk_agent_up Agent process availability\n");
    out.push_str("# TYPE tqsdk_agent_up gauge\n");
    out.push_str("tqsdk_agent_up 1\n");
    out.push_str("# HELP tqsdk_agent_uptime_seconds Agent uptime in seconds\n");
    out.push_str("# TYPE tqsdk_agent_uptime_seconds gauge\n");
    out.push_str(&format!(
        "tqsdk_agent_uptime_seconds {}\n",
        info.uptime_ms as f64 / 1000.0
    ));
    out.push_str("# HELP tqsdk_agent_gateways Managed gateway count\n");
    out.push_str("# TYPE tqsdk_agent_gateways gauge\n");
    out.push_str(&format!("tqsdk_agent_gateways {}\n", info.gateways));
    for status in &statuses {
        out.push_str(&format!(
            "tqsdk_agent_gateway_state{{gateway=\"{}\",state=\"{}\"}} 1\n",
            prom_escape(&status.id),
            status.state.as_str()
        ));
        out.push_str(&format!(
            "tqsdk_agent_gateway_restarts{{gateway=\"{}\"}} {}\n",
            prom_escape(&status.id),
            status.restarts
        ));
        out.push_str(&format!(
            "tqsdk_agent_gateway_config_version{{gateway=\"{}\"}} {}\n",
            prom_escape(&status.id),
            status.config_version
        ));
    }
    Response::builder()
        .status(StatusCode::OK)
        .header(
            header::CONTENT_TYPE,
            "text/plain; version=0.0.4; charset=utf-8",
        )
        .body(Body::from(out))
        .unwrap_or_else(|_| (StatusCode::INTERNAL_SERVER_ERROR, "metrics error").into_response())
}

fn prom_escape(value: &str) -> String {
    value
        .replace('\\', "\\\\")
        .replace('"', "\\\"")
        .replace('\n', "\\n")
}

async fn healthz(State(state): State<ServerState>) -> ApiResponse {
    let info = state.runtime.info();
    ok(json!({
        "ok": true,
        "service": "tqsdk-agent",
        "agent_id": info.agent_id,
        "version": info.version,
        "api_version": info.api_version,
    }))
}

async fn info(State(state): State<ServerState>) -> ApiResponse {
    ok(json!(state.runtime.info()))
}

async fn list_gateways(State(state): State<ServerState>) -> ApiResponse {
    ok(json!({"gateways": state.runtime.statuses()}))
}

async fn get_gateway(
    State(state): State<ServerState>,
    AxumPath(id): AxumPath<String>,
) -> ApiResponse {
    match state.runtime.status(&id) {
        Some(status) => ok(json!(status)),
        None => api_error(StatusCode::NOT_FOUND, format!("gateway '{id}' not found")),
    }
}

async fn put_gateway(
    State(state): State<ServerState>,
    AxumPath(id): AxumPath<String>,
    Json(mut spec): Json<ManagedGatewaySpec>,
) -> ApiResponse {
    if spec.id.is_empty() {
        spec.id = id.clone();
    }
    if spec.id != id {
        return api_error(
            StatusCode::BAD_REQUEST,
            format!("gateway id '{}' does not match path id '{id}'", spec.id),
        );
    }
    match state.runtime.put_gateway(spec).await {
        Ok(status) => ok(json!(status)),
        Err(error) => api_error(StatusCode::BAD_REQUEST, error),
    }
}

async fn restart_gateway(
    State(state): State<ServerState>,
    AxumPath(id): AxumPath<String>,
) -> ApiResponse {
    match state.runtime.restart_gateway(&id).await {
        Ok(status) => ok(json!(status)),
        Err(error) if error.contains("not found") => api_error(StatusCode::NOT_FOUND, error),
        Err(error) => api_error(StatusCode::BAD_REQUEST, error),
    }
}

async fn delete_gateway(
    State(state): State<ServerState>,
    AxumPath(id): AxumPath<String>,
) -> ApiResponse {
    match state.runtime.delete_gateway(&id).await {
        Ok(response) => ok(json!(response)),
        Err(error) if error.contains("not found") => api_error(StatusCode::NOT_FOUND, error),
        Err(error) => api_error(StatusCode::INTERNAL_SERVER_ERROR, error),
    }
}

async fn fallback() -> ApiResponse {
    api_error(StatusCode::NOT_FOUND, "not found".to_string())
}

fn ok(body: Value) -> ApiResponse {
    (StatusCode::OK, Json(body))
}

fn api_error(status: StatusCode, message: String) -> ApiResponse {
    (status, Json(json!({"error": message})))
}
