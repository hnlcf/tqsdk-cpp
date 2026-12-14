use std::collections::HashMap;
use std::future::Future;
use std::sync::Arc;
use std::time::Duration;

use axum::extract::{DefaultBodyLimit, Path as AxumPath, Query, Request, State};
use axum::http::{StatusCode, header};
use axum::middleware::{self, Next};
use axum::response::{IntoResponse, Response};
use axum::routing::{get, post, put};
use axum::{Json, Router};
use serde::Deserialize;
use serde_json::{Value, json};
use tower_http::trace::TraceLayer;
use tqsdk_catalog::Catalog;

use crate::config::AdminConfig;
use crate::manager::{
    AccountCreateRequest, GatewayUpsertRequest, HostUpsertRequest, ManagerError, NodeManager,
    SharedMdRequest,
};

#[derive(Clone)]
struct AdminState {
    manager: NodeManager,
    token: String,
    catalog: Arc<Catalog>,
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
    let state = AdminState {
        manager,
        token: config.token.clone(),
        catalog,
    };
    let router = Router::new()
        .route("/healthz", get(healthz))
        .route("/admin/status", get(status))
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
        .fallback(fallback)
        .layer(DefaultBodyLimit::max(1024 * 1024))
        .layer(TraceLayer::new_for_http())
        .layer(middleware::from_fn_with_state(state.clone(), require_admin))
        .with_state(state);
    let listener = tokio::net::TcpListener::bind((config.bind.as_str(), config.port))
        .await
        .map_err(|error| format!("bind admin {}:{}: {error}", config.bind, config.port))?;
    let local = listener
        .local_addr()
        .map_err(|error| format!("admin local_addr: {error}"))?;
    tracing::info!(%local, bind = %config.bind, "node admin API listening");
    axum::serve(listener, router)
        .with_graceful_shutdown(shutdown)
        .await
        .map_err(|error| format!("admin server: {error}"))?;
    Ok(())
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

async fn require_admin(State(state): State<AdminState>, request: Request, next: Next) -> Response {
    if request.uri().path() == "/healthz" {
        return next.run(request).await;
    }
    if state.token.is_empty() {
        return api_error(StatusCode::UNAUTHORIZED, "admin token is not configured")
            .into_response();
    }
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
        });
    let allowed =
        supplied.is_some_and(|token| constant_time_eq(token.as_bytes(), state.token.as_bytes()));
    if allowed {
        next.run(request).await
    } else {
        tracing::warn!(path = %request.uri().path(), "admin auth rejected");
        api_error(StatusCode::UNAUTHORIZED, "unauthorized").into_response()
    }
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

#[allow(dead_code)]
fn _keep_query_type(_: HashMap<String, String>) {}
