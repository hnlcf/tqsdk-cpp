use std::collections::VecDeque;
use std::fs::{File, OpenOptions};
use std::future::Future;
use std::io::Write;
#[cfg(unix)]
use std::os::unix::fs::OpenOptionsExt;
use std::path::PathBuf;
use std::sync::{Arc, Mutex};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use axum::body::Body;
use axum::extract::{DefaultBodyLimit, Path as AxumPath, Query, Request, State};
use axum::http::{HeaderValue, Method, StatusCode, header};
use axum::middleware::{self, Next};
use axum::response::{IntoResponse, Response};
use axum::routing::{get, post, put};
use axum::{Json, Router};
use serde::Deserialize;
use serde_json::{Value, json};
use tokio::net::{TcpListener, TcpStream};
use tokio_rustls::TlsAcceptor;
use tower_http::trace::TraceLayer;
use tqsdk_catalog::Catalog;

use crate::config::AdminConfig;
use crate::manager::{
    AccountCreateRequest, GatewayUpsertRequest, HostUpsertRequest, ManagerError, NodeManager,
    SharedMdRequest,
};

const AUDIT_RING_LIMIT: usize = 500;

struct AuditLog {
    inner: Mutex<AuditInner>,
}

struct AuditInner {
    file: Option<File>,
    recent: VecDeque<Value>,
}

impl AuditLog {
    fn new(path: Option<&PathBuf>) -> Result<Self, String> {
        let file = match path {
            Some(path) => {
                if let Some(parent) = path.parent()
                    && !parent.as_os_str().is_empty()
                {
                    std::fs::create_dir_all(parent).map_err(|error| {
                        format!("create admin audit dir {}: {error}", parent.display())
                    })?;
                    #[cfg(unix)]
                    {
                        use std::os::unix::fs::PermissionsExt;
                        let _ = std::fs::set_permissions(
                            parent,
                            std::fs::Permissions::from_mode(0o700),
                        );
                    }
                }
                let mut options = OpenOptions::new();
                options.create(true).append(true);
                #[cfg(unix)]
                options.mode(0o600);
                let file = options
                    .open(path)
                    .map_err(|error| format!("open admin audit log {}: {error}", path.display()))?;
                #[cfg(unix)]
                {
                    use std::os::unix::fs::PermissionsExt;
                    let _ = std::fs::set_permissions(path, std::fs::Permissions::from_mode(0o600));
                }
                Some(file)
            }
            None => None,
        };
        Ok(Self {
            inner: Mutex::new(AuditInner {
                file,
                recent: VecDeque::new(),
            }),
        })
    }

    fn record(&self, entry: Value) {
        let mut inner = self
            .inner
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        inner.recent.push_back(entry.clone());
        while inner.recent.len() > AUDIT_RING_LIMIT {
            inner.recent.pop_front();
        }
        if let Some(file) = inner.file.as_mut()
            && let Ok(line) = serde_json::to_string(&entry)
        {
            let _ = file.write_all(line.as_bytes());
            let _ = file.write_all(b"\n");
            let _ = file.flush();
        }
    }

    fn recent(&self, limit: usize) -> Vec<Value> {
        let inner = self
            .inner
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        let take = limit.min(inner.recent.len());
        inner
            .recent
            .iter()
            .skip(inner.recent.len() - take)
            .cloned()
            .collect()
    }
}

#[derive(Clone)]
struct AdminState {
    manager: NodeManager,
    token: String,
    token_file: Option<PathBuf>,
    audit: Arc<AuditLog>,
    catalog: Arc<Catalog>,
    allowed_origins: Vec<String>,
}

impl AdminState {
    fn expected_token(&self) -> Result<String, String> {
        if let Some(path) = &self.token_file {
            let text = std::fs::read_to_string(path)
                .map_err(|error| format!("read admin token file {}: {error}", path.display()))?;
            let token = text.trim().to_string();
            if token.is_empty() {
                return Err(format!("admin token file {} is empty", path.display()));
            }
            Ok(token)
        } else if self.token.is_empty() {
            Err("admin token is not configured".to_string())
        } else {
            Ok(self.token.clone())
        }
    }
}

type ApiResponse = (StatusCode, Json<Value>);

pub async fn serve_admin<F>(
    manager: NodeManager,
    catalog: Arc<Catalog>,
    config: &AdminConfig,
    shutdown: F,
) -> Result<(), String>
where
    F: Future<Output = ()> + Send + 'static,
{
    let audit = Arc::new(AuditLog::new(config.audit_log.as_ref())?);
    let state = AdminState {
        manager,
        token: config.token.clone(),
        token_file: config.token_file.clone(),
        audit,
        catalog,
        allowed_origins: config.allowed_origins.clone(),
    };
    let router = Router::new()
        .route("/healthz", get(healthz))
        .route("/admin/status", get(status))
        .route("/admin/audit", get(audit_log))
        .route("/admin/metrics", get(admin_metrics))
        .route("/admin/hosts", get(list_hosts).post(add_host))
        .route("/admin/hosts/{id}", axum::routing::delete(delete_host))
        .route("/admin/gateways", get(list_gateways).post(upsert_gateway))
        .route(
            "/admin/gateways/{id}",
            get(get_gateway).put(put_gateway).delete(delete_gateway),
        )
        .route("/admin/gateways/{id}/restart", post(restart_gateway))
        .route("/admin/accounts", get(list_accounts).post(add_account))
        .route(
            "/admin/accounts/{id}",
            axum::routing::delete(delete_account),
        )
        .route("/admin/market-data", put(set_market_data))
        .route("/admin/archive/status", get(archive_status))
        .route("/admin/archive/backup", post(archive_backup))
        .fallback(fallback)
        .layer(DefaultBodyLimit::max(1024 * 1024))
        .layer(TraceLayer::new_for_http())
        .layer(middleware::from_fn_with_state(state.clone(), require_admin))
        .with_state(state);
    let listener = TcpListener::bind((config.bind.as_str(), config.port))
        .await
        .map_err(|error| format!("bind admin {}:{}: {error}", config.bind, config.port))?;
    let local = listener
        .local_addr()
        .map_err(|error| format!("admin local_addr: {error}"))?;
    if let Some(tls) = &config.tls {
        let server_config = tls.server_config().map_err(|error| error.to_string())?;
        let acceptor = TlsAcceptor::from(Arc::new(server_config));
        let tls_listener = AdminTlsListener {
            listener,
            acceptor,
            local,
        };
        tracing::info!(%local, bind = %config.bind, "node admin API listening (TLS)");
        axum::serve(tls_listener, router)
            .with_graceful_shutdown(shutdown)
            .await
            .map_err(|error| format!("admin TLS server: {error}"))?;
    } else {
        tracing::info!(%local, bind = %config.bind, "node admin API listening");
        axum::serve(listener, router)
            .with_graceful_shutdown(shutdown)
            .await
            .map_err(|error| format!("admin server: {error}"))?;
    }
    Ok(())
}

struct AdminTlsListener {
    listener: TcpListener,
    acceptor: TlsAcceptor,
    local: std::net::SocketAddr,
}

impl axum::serve::Listener for AdminTlsListener {
    type Io = tokio_rustls::server::TlsStream<TcpStream>;
    type Addr = std::net::SocketAddr;

    async fn accept(&mut self) -> (Self::Io, Self::Addr) {
        loop {
            match self.listener.accept().await {
                Ok((stream, _peer)) => match self.acceptor.accept(stream).await {
                    Ok(tls) => return (tls, self.local),
                    Err(error) => {
                        tracing::warn!(%error, "admin TLS handshake failed");
                        continue;
                    }
                },
                Err(error) => {
                    tracing::warn!(%error, "admin TCP accept failed");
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

fn apply_cors_headers(mut response: Response, origin: Option<&str>, allowed: bool) -> Response {
    if allowed
        && let Some(origin) = origin
        && let Ok(value) = HeaderValue::from_str(origin)
    {
        let headers = response.headers_mut();
        headers.insert("access-control-allow-origin", value);
        headers.insert(
            "access-control-allow-methods",
            HeaderValue::from_static("GET, POST, PUT, DELETE, OPTIONS"),
        );
        headers.insert(
            "access-control-allow-headers",
            HeaderValue::from_static("authorization, content-type, x-tqsdk-admin-token"),
        );
        headers.insert("access-control-max-age", HeaderValue::from_static("600"));
        headers.insert(header::VARY, HeaderValue::from_static("Origin"));
    }
    response
}

async fn require_admin(State(state): State<AdminState>, request: Request, next: Next) -> Response {
    let origin = request
        .headers()
        .get(header::ORIGIN)
        .and_then(|value| value.to_str().ok())
        .map(str::to_string);
    let cors_allowed = origin.as_deref().is_some_and(|origin| {
        state
            .allowed_origins
            .iter()
            .any(|allowed| allowed == "*" || allowed == origin)
    });
    if request.method() == Method::OPTIONS {
        let response = if cors_allowed {
            Response::builder()
                .status(StatusCode::NO_CONTENT)
                .body(Body::empty())
                .unwrap_or_else(|_| StatusCode::NO_CONTENT.into_response())
        } else {
            api_error(StatusCode::FORBIDDEN, "origin not allowed").into_response()
        };
        return apply_cors_headers(response, origin.as_deref(), cors_allowed);
    }
    if request.uri().path() == "/healthz" {
        let response = next.run(request).await;
        return apply_cors_headers(response, origin.as_deref(), cors_allowed);
    }
    let method = request.method().as_str().to_string();
    let path = request.uri().path().to_string();
    let supplied = request
        .headers()
        .get("x-tqsdk-admin-token")
        .and_then(|value| value.to_str().ok())
        .or_else(|| {
            request
                .headers()
                .get(header::AUTHORIZATION)
                .and_then(|value| value.to_str().ok())
                .and_then(|value| value.strip_prefix("Bearer "))
        })
        .map(str::to_string);
    let expected = match state.expected_token() {
        Ok(token) => Some(token),
        Err(error) => {
            tracing::error!(%error, "admin token unavailable");
            None
        }
    };
    let allowed = match (supplied.as_deref(), expected.as_deref()) {
        (Some(supplied), Some(expected)) => {
            constant_time_eq(supplied.as_bytes(), expected.as_bytes())
        }
        _ => false,
    };
    let response = if allowed {
        next.run(request).await
    } else {
        tracing::warn!(path = %path, method = %method, "admin auth rejected");
        api_error(StatusCode::UNAUTHORIZED, "unauthorized").into_response()
    };
    let response = apply_cors_headers(response, origin.as_deref(), cors_allowed);
    state.audit.record(json!({
        "ts_ms": now_ms(),
        "method": method,
        "path": path,
        "status": response.status().as_u16(),
        "auth": allowed,
    }));
    response
}

fn now_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_millis() as u64)
        .unwrap_or(0)
}

#[derive(Debug, Deserialize, Default)]
struct AuditQuery {
    #[serde(default)]
    limit: Option<usize>,
}

async fn audit_log(
    State(state): State<AdminState>,
    Query(query): Query<AuditQuery>,
) -> ApiResponse {
    let limit = query.limit.unwrap_or(100).clamp(1, 1000);
    ok(json!({ "entries": state.audit.recent(limit) }))
}

async fn admin_metrics(State(state): State<AdminState>) -> Response {
    let status = match state.manager.admin_status_json().await {
        Ok(value) => value,
        Err(error) => {
            return api_error(StatusCode::INTERNAL_SERVER_ERROR, error.to_string()).into_response();
        }
    };
    let accounts = match state.manager.list_accounts_json().await {
        Ok(value) => value,
        Err(error) => {
            return api_error(StatusCode::INTERNAL_SERVER_ERROR, error.to_string()).into_response();
        }
    };
    let gateways = match state.manager.list_gateways_json().await {
        Ok(value) => value,
        Err(error) => {
            return api_error(StatusCode::INTERNAL_SERVER_ERROR, error.to_string()).into_response();
        }
    };
    let mut out = String::new();
    out.push_str("# HELP tqsdk_node_up Node manager availability\n");
    out.push_str("# TYPE tqsdk_node_up gauge\n");
    out.push_str("tqsdk_node_up 1\n");
    out.push_str("# HELP tqsdk_node_md_connected Shared market-data connection state\n");
    out.push_str("# TYPE tqsdk_node_md_connected gauge\n");
    out.push_str(&format!(
        "tqsdk_node_md_connected {}\n",
        bool_metric(status.pointer("/md/connected").and_then(Value::as_bool))
    ));
    out.push_str("# HELP tqsdk_node_md_ready Shared market-data readiness\n");
    out.push_str("# TYPE tqsdk_node_md_ready gauge\n");
    out.push_str(&format!(
        "tqsdk_node_md_ready {}\n",
        bool_metric(status.pointer("/md/ready").and_then(Value::as_bool))
    ));
    out.push_str("# HELP tqsdk_node_accounts Configured account count\n");
    out.push_str("# TYPE tqsdk_node_accounts gauge\n");
    out.push_str(&format!(
        "tqsdk_node_accounts {}\n",
        accounts
            .get("accounts")
            .and_then(Value::as_array)
            .map(Vec::len)
            .unwrap_or(0)
    ));
    out.push_str("# HELP tqsdk_node_gateways Configured gateway count\n");
    out.push_str("# TYPE tqsdk_node_gateways gauge\n");
    out.push_str(&format!(
        "tqsdk_node_gateways {}\n",
        gateways
            .get("gateways")
            .and_then(Value::as_array)
            .map(Vec::len)
            .unwrap_or(0)
    ));
    out.push_str("# HELP tqsdk_node_hosts Configured agent host count\n");
    out.push_str("# TYPE tqsdk_node_hosts gauge\n");
    out.push_str(&format!(
        "tqsdk_node_hosts {}\n",
        status.get("hosts").and_then(Value::as_u64).unwrap_or(0)
    ));
    if let Some(list) = accounts.get("accounts").and_then(Value::as_array) {
        for account in list {
            let id = account.get("id").and_then(Value::as_str).unwrap_or("");
            if id.is_empty() {
                continue;
            }
            for (metric, key) in [
                ("tqsdk_node_account_ready", "ready"),
                ("tqsdk_node_account_md_ready", "md_ready"),
                ("tqsdk_node_account_td_ready", "td_ready"),
            ] {
                out.push_str(&format!(
                    "{}{{account=\"{}\"}} {}\n",
                    metric,
                    prom_escape(id),
                    bool_metric(account.get(key).and_then(Value::as_bool))
                ));
            }
        }
    }
    if let Some(list) = gateways.get("gateways").and_then(Value::as_array) {
        for gateway in list {
            let id = gateway.get("id").and_then(Value::as_str).unwrap_or("");
            if id.is_empty() {
                continue;
            }
            let role = gateway.get("role").and_then(Value::as_str).unwrap_or("");
            let ownership = gateway
                .get("ownership")
                .and_then(Value::as_str)
                .unwrap_or("");
            let host = gateway.get("host").and_then(Value::as_str).unwrap_or("");
            let state_name = gateway.get("state").and_then(Value::as_str).unwrap_or("");
            let shared = gateway
                .pointer("/md/shared")
                .and_then(Value::as_bool)
                .unwrap_or(false);
            out.push_str(&format!(
                "tqsdk_node_gateway_state{{gateway=\"{}\",role=\"{}\",ownership=\"{}\",host=\"{}\",state=\"{}\",shared_md=\"{}\"}} 1\n",
                prom_escape(id),
                prom_escape(role),
                prom_escape(ownership),
                prom_escape(host),
                prom_escape(state_name),
                shared
            ));
            if let Some(restarts) = gateway.get("restarts").and_then(Value::as_u64) {
                out.push_str(&format!(
                    "tqsdk_node_gateway_restarts{{gateway=\"{}\"}} {}\n",
                    prom_escape(id),
                    restarts
                ));
            }
        }
    }
    Response::builder()
        .status(StatusCode::OK)
        .header(
            header::CONTENT_TYPE,
            "text/plain; version=0.0.4; charset=utf-8",
        )
        .body(Body::from(out))
        .unwrap_or_else(|_| StatusCode::INTERNAL_SERVER_ERROR.into_response())
}

fn bool_metric(value: Option<bool>) -> u8 {
    if value.unwrap_or(false) { 1 } else { 0 }
}

fn prom_escape(value: &str) -> String {
    value
        .replace('\\', "\\\\")
        .replace('"', "\\\"")
        .replace('\n', "\\n")
}

async fn healthz(State(state): State<AdminState>) -> ApiResponse {
    ok(json!({
        "ok": true,
        "service": "tqsdk-node-admin",
        "version": env!("CARGO_PKG_VERSION"),
        "admin": true,
        "catalog_loaded": state.catalog.status_json()["loaded"],
    }))
}

async fn status(State(state): State<AdminState>) -> ApiResponse {
    match state.manager.admin_status_json().await {
        Ok(mut value) => {
            value["catalog"] = state.catalog.status_json();
            ok(value)
        }
        Err(error) => manager_error(error),
    }
}

async fn list_hosts(State(state): State<AdminState>) -> ApiResponse {
    ok(state.manager.list_hosts_json().await)
}

async fn add_host(
    State(state): State<AdminState>,
    Json(request): Json<HostUpsertRequest>,
) -> ApiResponse {
    match state.manager.add_host(request).await {
        Ok(value) => ok(value),
        Err(error) => manager_error(error),
    }
}

async fn delete_host(
    State(state): State<AdminState>,
    AxumPath(id): AxumPath<String>,
) -> ApiResponse {
    match state.manager.delete_host(&id).await {
        Ok(()) => ok(json!({"ok": true, "id": id})),
        Err(error) => manager_error(error),
    }
}

async fn list_gateways(State(state): State<AdminState>) -> ApiResponse {
    match state.manager.list_gateways_json().await {
        Ok(value) => ok(value),
        Err(error) => manager_error(error),
    }
}

async fn get_gateway(
    State(state): State<AdminState>,
    AxumPath(id): AxumPath<String>,
) -> ApiResponse {
    match state.manager.gateway_json(&id).await {
        Ok(value) => ok(value),
        Err(error) => manager_error(error),
    }
}

async fn upsert_gateway(
    State(state): State<AdminState>,
    Json(request): Json<GatewayUpsertRequest>,
) -> ApiResponse {
    match state.manager.upsert_gateway(request).await {
        Ok(value) => ok(value),
        Err(error) => manager_error(error),
    }
}

async fn put_gateway(
    State(state): State<AdminState>,
    AxumPath(id): AxumPath<String>,
    Json(mut request): Json<GatewayUpsertRequest>,
) -> ApiResponse {
    request.set_id_if_empty(&id);
    if request.id() != id {
        return api_error(
            StatusCode::BAD_REQUEST,
            format!(
                "gateway id '{}' does not match path id '{id}'",
                request.id()
            ),
        );
    }
    match state.manager.upsert_gateway(request).await {
        Ok(value) => ok(value),
        Err(error) => manager_error(error),
    }
}

async fn restart_gateway(
    State(state): State<AdminState>,
    AxumPath(id): AxumPath<String>,
) -> ApiResponse {
    match state.manager.restart_gateway(&id).await {
        Ok(value) => ok(value),
        Err(error) => manager_error(error),
    }
}

#[derive(Debug, Deserialize, Default)]
struct ForceQuery {
    #[serde(default)]
    force: bool,
}

async fn delete_gateway(
    State(state): State<AdminState>,
    AxumPath(id): AxumPath<String>,
    Query(query): Query<ForceQuery>,
) -> ApiResponse {
    match state.manager.delete_gateway(&id, query.force).await {
        Ok(()) => ok(json!({"ok": true, "id": id})),
        Err(error) => manager_error(error),
    }
}

async fn list_accounts(State(state): State<AdminState>) -> ApiResponse {
    match state.manager.list_accounts_json().await {
        Ok(value) => ok(value),
        Err(error) => manager_error(error),
    }
}

async fn add_account(
    State(state): State<AdminState>,
    Json(request): Json<AccountCreateRequest>,
) -> ApiResponse {
    match state.manager.add_account(request).await {
        Ok(value) => ok(value),
        Err(error) => manager_error(error),
    }
}

async fn delete_account(
    State(state): State<AdminState>,
    AxumPath(id): AxumPath<String>,
    Query(query): Query<ForceQuery>,
) -> ApiResponse {
    match state.manager.delete_account(&id, query.force).await {
        Ok(()) => ok(json!({"ok": true, "id": id})),
        Err(error) => manager_error(error),
    }
}

async fn set_market_data(
    State(state): State<AdminState>,
    Json(request): Json<SharedMdRequest>,
) -> ApiResponse {
    match state.manager.set_shared_md(request).await {
        Ok(value) => ok(value),
        Err(error) => manager_error(error),
    }
}

async fn archive_status(State(state): State<AdminState>) -> ApiResponse {
    let (base, token, tls) = state.manager.archive_endpoint();
    let result = tokio::task::spawn_blocking(move || {
        fetch_archive_status(&base, token.as_deref(), tls.as_ref())
    })
    .await;
    match result {
        Ok(Ok(value)) => ok(value),
        Ok(Err(error)) => api_error(StatusCode::BAD_GATEWAY, error),
        Err(error) => api_error(
            StatusCode::INTERNAL_SERVER_ERROR,
            format!("archive status task failed: {error}"),
        ),
    }
}

#[derive(Debug, Deserialize, Default)]
struct BackupQuery {
    #[serde(default)]
    keep: Option<usize>,
}

async fn archive_backup(
    State(state): State<AdminState>,
    Query(query): Query<BackupQuery>,
) -> ApiResponse {
    let (base, token, tls) = state.manager.archive_endpoint();
    let keep = query.keep;
    let result = tokio::task::spawn_blocking(move || {
        post_archive_backup(&base, token.as_deref(), tls.as_ref(), keep)
    })
    .await;
    match result {
        Ok(Ok(value)) => ok(value),
        Ok(Err(error)) => api_error(StatusCode::BAD_GATEWAY, error),
        Err(error) => api_error(
            StatusCode::INTERNAL_SERVER_ERROR,
            format!("archive backup task failed: {error}"),
        ),
    }
}

fn post_archive_backup(
    base: &str,
    token: Option<&str>,
    tls: Option<&tqsdk_ipc::TlsOptions>,
    keep: Option<usize>,
) -> Result<Value, String> {
    let mut builder = ureq::AgentBuilder::new()
        .timeout_connect(Duration::from_secs(2))
        .timeout_read(Duration::from_secs(600))
        .timeout_write(Duration::from_secs(5));
    if let Some(tls) = tls {
        let config = tls.client_config().map_err(|error| error.to_string())?;
        builder = builder.tls_config(Arc::new(config));
    }
    let agent = builder.build();
    let base = base.trim_end_matches('/');
    let target = match keep {
        Some(value) => format!("{base}/v1/backup?keep={value}"),
        None => format!("{base}/v1/backup"),
    };
    let mut request = agent.post(&target);
    if let Some(token) = token
        && !token.is_empty()
    {
        request = request.set("Authorization", token);
    }
    let response = request.call().map_err(|error| error.to_string())?;
    let text = response
        .into_string()
        .map_err(|error| format!("read archive backup response: {error}"))?;
    if text.trim().is_empty() {
        return Ok(Value::Null);
    }
    serde_json::from_str(&text).map_err(|error| format!("decode archive backup JSON: {error}"))
}

fn fetch_archive_status(
    base: &str,
    token: Option<&str>,
    tls: Option<&tqsdk_ipc::TlsOptions>,
) -> Result<Value, String> {
    let mut builder = ureq::AgentBuilder::new()
        .timeout_connect(Duration::from_secs(2))
        .timeout_read(Duration::from_secs(10))
        .timeout_write(Duration::from_secs(5));
    if let Some(tls) = tls {
        let config = tls.client_config().map_err(|error| error.to_string())?;
        builder = builder.tls_config(Arc::new(config));
    }
    let agent = builder.build();
    let base = base.trim_end_matches('/');
    let get = |path: &str| -> Result<Value, String> {
        let mut request = agent.get(&format!("{base}{path}"));
        if let Some(token) = token
            && !token.is_empty()
        {
            request = request.set("Authorization", token);
        }
        let response = request.call().map_err(|error| error.to_string())?;
        let text = response
            .into_string()
            .map_err(|error| format!("read archive response: {error}"))?;
        if text.trim().is_empty() {
            return Ok(Value::Null);
        }
        serde_json::from_str(&text).map_err(|error| format!("decode archive JSON: {error}"))
    };
    let health = get("/healthz")?;
    let status = get("/v1/status").ok();
    let tick = get("/v1/services/tick").ok();
    Ok(json!({
        "base_url": base,
        "health": health,
        "status": status,
        "tick": tick,
    }))
}

async fn fallback() -> ApiResponse {
    api_error(StatusCode::NOT_FOUND, "not found")
}

fn ok(body: Value) -> ApiResponse {
    (StatusCode::OK, Json(body))
}

fn api_error(status: StatusCode, message: impl Into<String>) -> ApiResponse {
    (status, Json(json!({"error": message.into()})))
}

fn manager_error(error: ManagerError) -> ApiResponse {
    let status =
        StatusCode::from_u16(error.status_code()).unwrap_or(StatusCode::INTERNAL_SERVER_ERROR);
    api_error(status, error.to_string())
}
