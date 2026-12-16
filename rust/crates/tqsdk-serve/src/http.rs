use std::collections::{BTreeMap, BTreeSet, HashMap};
use std::fs::OpenOptions;
use std::io::{self, Read, Write};
use std::path::PathBuf;
use std::sync::Arc;
use std::time::{SystemTime, UNIX_EPOCH};

use serde::{Deserialize, Serialize};

use axum::extract::Request;
use axum::extract::rejection::JsonRejection;
use axum::extract::ws::{WebSocketUpgrade, rejection::WebSocketUpgradeRejection};
use axum::extract::{DefaultBodyLimit, Path, Query, State};
use axum::http::{Method, StatusCode, header};
use axum::middleware::{self, Next};
use axum::response::{IntoResponse, Response};
use axum::routing::{delete, get, post};
use axum::{Json, Router};
use serde_json::{Value, json};
use tokio::net::TcpListener;
use tower_http::trace::TraceLayer;
use tqsdk_catalog::{Catalog, Instrument};

use crate::actor::{ActorError, ActorHandle, CURRENT_ACCOUNT, ReadRequest};
use crate::options::{self as option_math, OptionModel, Right};
use crate::risk::RiskRuleSpec;
use crate::tasks::{AlgoTaskRequest, OrderTaskRequest, TargetTaskRequest, TaskError, TaskManager};
use crate::trading::{
    BankBalanceRequest, FlattenRequest, InsertOrderRequest, ReverseRequest, RollRequest,
    SettlementConfirmRequest, TradeError, TradingService, TransferRequest,
};
use crate::ws;

const OPENAPI_JSON: &str = include_str!("../../../../docs/openapi/tqsdk.openapi.json");
const OPENAPI_YAML: &str = include_str!("../../../../docs/openapi/tqsdk.openapi.yaml");
const SWAGGER_UI_CSS: &str = include_str!("../../../../docs/openapi/swagger-ui/swagger-ui.css");
const SWAGGER_UI_JS: &str =
    include_str!("../../../../docs/openapi/swagger-ui/swagger-ui-bundle.js");
const OPENAPI_DOCS_HTML: &str = r#"<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>TQSDK API Docs</title>
  <link rel="stylesheet" href="docs/assets/swagger-ui.css">
  <style>body{margin:0;background:#fafafa}#fallback{display:none;padding:24px;font-family:system-ui,sans-serif}</style>
</head>
<body>
  <div id="swagger-ui"></div>
  <div id="fallback">
    <h1>TQSDK OpenAPI</h1>
    <p>Swagger UI assets are unavailable. Open the raw specification:</p>
    <ul>
      <li><a href="/openapi.json">/openapi.json</a></li>
      <li><a href="/openapi.yaml">/openapi.yaml</a></li>
    </ul>
  </div>
  <script src="docs/assets/swagger-ui-bundle.js"></script>
  <script>
    window.addEventListener('load', function () {
      if (!window.SwaggerUIBundle) {
        document.getElementById('fallback').style.display = 'block';
        return;
      }
      window.SwaggerUIBundle({
        url: '/openapi.json',
        dom_id: '#swagger-ui',
        deepLinking: true,
        persistAuthorization: true,
        tryItOutEnabled: true
      });
    });
  </script>
</body>
</html>
"#;

#[derive(Clone)]
pub struct AppState {
    pub actor: ActorHandle,
    pub trading: TradingService,
    pub tasks: TaskManager,
    pub catalog: std::sync::Arc<Catalog>,
    pub archive_url: String,
    pub archive_token: Option<String>,
    pub archive_agent: ureq::Agent,
    pub transfers: Arc<tokio::sync::Mutex<TransferBook>>,
}

#[derive(Default, Serialize, Deserialize)]
pub struct TransferBook {
    #[serde(default)]
    records: BTreeMap<String, TransferRecord>,
    #[serde(default)]
    daily: BTreeMap<String, f64>,
    #[serde(skip)]
    path: Option<PathBuf>,
}

#[derive(Serialize, Deserialize)]
struct TransferRecord {
    fingerprint: String,
    response: Value,
}

fn transfer_record_key(account: &str, key: &str) -> String {
    format!("{account}\u{1f}{key}")
}

fn transfer_daily_key(account: &str, day: &str) -> String {
    format!("{account}\u{1f}{day}")
}

impl TransferBook {
    pub fn with_store(path: Option<PathBuf>) -> Self {
        let path = path.or_else(|| {
            std::env::var("TQSDK_TRANSFER_BOOK_FILE")
                .ok()
                .map(|value| value.trim().to_string())
                .filter(|value| !value.is_empty())
                .map(PathBuf::from)
        });
        let Some(path) = path else {
            return Self::default();
        };
        let mut book = match std::fs::read_to_string(&path) {
            Ok(text) => match serde_json::from_str::<TransferBook>(&text) {
                Ok(mut loaded) => {
                    loaded.path = Some(path.clone());
                    loaded
                }
                Err(error) => {
                    tracing::warn!(
                        path = %path.display(),
                        %error,
                        "transfer book is not valid JSON; starting with an empty book"
                    );
                    Self {
                        path: Some(path.clone()),
                        ..Self::default()
                    }
                }
            },
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => Self {
                path: Some(path.clone()),
                ..Self::default()
            },
            Err(error) => {
                tracing::warn!(
                    path = %path.display(),
                    %error,
                    "transfer book could not be read; starting with an empty book"
                );
                Self {
                    path: Some(path.clone()),
                    ..Self::default()
                }
            }
        };
        // Bound persisted history even if the file was written by an older
        // build or an external tool.
        if book.records.len() > 10_000 {
            let excess = book.records.len() - 10_000;
            let keys: Vec<String> = book.records.keys().take(excess).cloned().collect();
            for key in keys {
                book.records.remove(&key);
            }
        }
        book
    }

    pub fn record_count(&self) -> usize {
        self.records.len()
    }

    pub fn daily_used(&self, account: &str, day: &str) -> f64 {
        self.daily
            .get(&transfer_daily_key(account, day))
            .copied()
            .unwrap_or(0.0)
    }

    fn persist(&self) {
        let Some(path) = &self.path else {
            return;
        };
        let result = (|| -> Result<(), String> {
            if let Some(parent) = path.parent()
                && !parent.as_os_str().is_empty()
            {
                std::fs::create_dir_all(parent)
                    .map_err(|error| format!("create transfer store dir: {error}"))?;
            }
            let bytes = serde_json::to_vec_pretty(self)
                .map_err(|error| format!("serialize transfer book: {error}"))?;
            let tmp = path.with_extension(format!("tmp.{}", std::process::id()));
            let mut options = OpenOptions::new();
            options.create(true).write(true).truncate(true);
            #[cfg(unix)]
            {
                use std::os::unix::fs::OpenOptionsExt;
                options.mode(0o600);
            }
            let mut file = options
                .open(&tmp)
                .map_err(|error| format!("open transfer book temp: {error}"))?;
            file.write_all(&bytes)
                .map_err(|error| format!("write transfer book temp: {error}"))?;
            file.sync_all()
                .map_err(|error| format!("sync transfer book temp: {error}"))?;
            drop(file);
            #[cfg(unix)]
            {
                use std::os::unix::fs::PermissionsExt;
                let _ = std::fs::set_permissions(&tmp, std::fs::Permissions::from_mode(0o600));
            }
            std::fs::rename(&tmp, path)
                .map_err(|error| format!("rename transfer book: {error}"))?;
            Ok(())
        })();
        if let Err(error) = result {
            tracing::warn!(path = %path.display(), %error, "transfer book persist failed");
        }
    }
}

fn fnv1a(bytes: &[u8], seed: u64) -> u64 {
    let mut hash = seed;
    for byte in bytes {
        hash ^= u64::from(*byte);
        hash = hash.wrapping_mul(0x100_0000_01b3);
    }
    hash
}

fn transfer_fingerprint(request: &TransferRequest) -> String {
    let payload = json!({
        "direction": request.direction.as_str(),
        "bank_id": request.bank_id,
        "bank_branch_id": request.bank_branch_id,
        "bank_account": request.bank_account,
        "bank_password": request.bank_password,
        "amount": request.amount,
        "customer_name": request.customer_name,
        "id_card_type": request.id_card_type,
        "id_card_no": request.id_card_no,
        "currency_id": request.currency_id,
    })
    .to_string();
    let first = fnv1a(payload.as_bytes(), 0xcbf2_9ce4_8422_2325);
    let second = fnv1a(payload.as_bytes(), 0x8422_2325_cbf2_9ce4);
    format!("{first:016x}{second:016x}")
}

fn sanitize_transfer_value(value: &Value) -> Value {
    match value {
        Value::Object(map) => Value::Object(
            map.iter()
                .filter(|(key, _)| {
                    !matches!(
                        key.to_ascii_lowercase().as_str(),
                        "bank_password" | "password" | "id_card_no" | "bank_password_enc"
                    )
                })
                .map(|(key, value)| (key.clone(), sanitize_transfer_value(value)))
                .collect(),
        ),
        Value::Array(items) => Value::Array(items.iter().map(sanitize_transfer_value).collect()),
        other => other.clone(),
    }
}

type ApiResponse = (StatusCode, Json<Value>);

async fn route_account(State(state): State<AppState>, request: Request, next: Next) -> Response {
    let account = query_account(request.uri().query().unwrap_or(""));
    if let Some(account) = &account
        && !state.actor.has_account(account)
    {
        return (
            StatusCode::NOT_FOUND,
            Json(json!({"account": account, "error": "account not found"})),
        )
            .into_response();
    }
    let account = account.unwrap_or_else(|| state.actor.settings().primary_account.clone());
    CURRENT_ACCOUNT.scope(account, next.run(request)).await
}

fn query_account(query: &str) -> Option<String> {
    query.split('&').find_map(|pair| {
        let (key, value) = pair.split_once('=')?;
        if key != "account" {
            return None;
        }
        let decoded = percent_decode(value)?;
        if decoded.is_empty() {
            None
        } else {
            Some(decoded)
        }
    })
}

fn percent_decode(value: &str) -> Option<String> {
    let bytes = value.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut index = 0;
    while index < bytes.len() {
        match bytes[index] {
            b'%' if index + 2 < bytes.len() => {
                let high = (bytes[index + 1] as char).to_digit(16)?;
                let low = (bytes[index + 2] as char).to_digit(16)?;
                out.push((high * 16 + low) as u8);
                index += 3;
            }
            b'+' => {
                out.push(b' ');
                index += 1;
            }
            byte => {
                out.push(byte);
                index += 1;
            }
        }
    }
    String::from_utf8(out).ok()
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

async fn request_log(request: Request, next: Next) -> Response {
    let method = request.method().clone();
    let path = request.uri().path().to_string();
    let started = std::time::Instant::now();
    let response = next.run(request).await;
    tracing::debug!(
        %method,
        %path,
        status = response.status().as_u16(),
        elapsed_ms = started.elapsed().as_millis() as u64,
        "HTTP request"
    );
    response
}

async fn require_auth(State(state): State<AppState>, request: Request, next: Next) -> Response {
    let Some(expected) = state.actor.settings().auth_token.clone() else {
        state.actor.record_auth(true);
        return next.run(request).await;
    };
    let path = request.uri().path();
    if matches!(
        path,
        "/healthz" | "/docs" | "/openapi.json" | "/openapi.yaml"
    ) || path.starts_with("/docs/")
    {
        state.actor.record_auth(true);
        return next.run(request).await;
    }
    let supplied = request
        .headers()
        .get("x-tqsdk-token")
        .and_then(|value| value.to_str().ok())
        .or_else(|| {
            request
                .headers()
                .get("authorization")
                .and_then(|value| value.to_str().ok())
                .and_then(|value| value.strip_prefix("Bearer "))
        });
    let allowed =
        supplied.is_some_and(|token| constant_time_eq(token.as_bytes(), expected.as_bytes()));
    state.actor.record_auth(allowed);
    if allowed {
        next.run(request).await
    } else {
        tracing::warn!(path = %request.uri().path(), "HTTP auth rejected");
        (
            StatusCode::UNAUTHORIZED,
            Json(json!({"error": "unauthorized"})),
        )
            .into_response()
    }
}

pub async fn serve(actor: ActorHandle) -> io::Result<()> {
    serve_with_catalog(actor, Catalog::new(Default::default())).await
}

pub async fn serve_with_catalog(
    actor: ActorHandle,
    catalog: std::sync::Arc<Catalog>,
) -> io::Result<()> {
    let settings = actor.settings();
    let listener = TcpListener::bind((settings.bind.as_str(), settings.port)).await?;
    tracing::info!(
        bind = %settings.bind,
        port = listener.local_addr()?.port(),
        ws = %settings.ws_path,
        "http/ws server listening"
    );
    serve_listener_with_catalog(actor, listener, catalog).await
}

pub async fn serve_with_catalog_shutdown<F>(
    actor: ActorHandle,
    catalog: std::sync::Arc<Catalog>,
    shutdown: F,
) -> io::Result<()>
where
    F: std::future::Future<Output = ()> + Send + 'static,
{
    let settings = actor.settings();
    let listener = TcpListener::bind((settings.bind.as_str(), settings.port)).await?;
    tracing::info!(
        bind = %settings.bind,
        port = listener.local_addr()?.port(),
        ws = %settings.ws_path,
        "http/ws server listening"
    );
    serve_listener_with_catalog_shutdown(actor, listener, catalog, shutdown).await
}

pub async fn serve_listener(actor: ActorHandle, listener: TcpListener) -> io::Result<()> {
    serve_listener_with_catalog(actor, listener, Catalog::new(Default::default())).await
}

pub async fn serve_listener_with_catalog(
    actor: ActorHandle,
    listener: TcpListener,
    catalog: std::sync::Arc<Catalog>,
) -> io::Result<()> {
    axum::serve(listener, app(actor, catalog)).await?;
    Ok(())
}

pub async fn serve_listener_with_catalog_shutdown<F>(
    actor: ActorHandle,
    listener: TcpListener,
    catalog: std::sync::Arc<Catalog>,
    shutdown: F,
) -> io::Result<()>
where
    F: std::future::Future<Output = ()> + Send + 'static,
{
    axum::serve(listener, app(actor, catalog))
        .with_graceful_shutdown(shutdown)
        .await?;
    Ok(())
}

fn app(actor: ActorHandle, catalog: std::sync::Arc<Catalog>) -> Router {
    let trading = TradingService::new(actor.clone());
    let task_manager = TaskManager::spawn(actor.clone());
    let settings = actor.settings();
    let state = AppState {
        actor,
        trading,
        tasks: task_manager,
        catalog,
        archive_url: settings.archive_url.clone(),
        archive_token: settings.archive_token.clone(),
        archive_agent: build_archive_agent(settings.archive_tls.as_ref()),
        transfers: Arc::new(tokio::sync::Mutex::new(TransferBook::with_store(
            settings.transfer_store.clone(),
        ))),
    };
    let ws_path = state.actor.settings().ws_path.clone();
    let router = Router::new()
        .route("/healthz", get(healthz))
        .route("/readyz", get(readyz))
        .route("/metrics", get(metrics))
        .route("/capabilities", get(capabilities))
        .route("/accounts", get(accounts).post(create_account))
        .route("/accounts/{id}", delete(delete_account))
        .route("/portfolio", get(portfolio))
        .route("/holiday/status", get(holiday_status))
        .route("/trading-status", get(trading_status))
        .route("/catalog/status", get(catalog_status))
        .route("/catalog/instruments", get(catalog_instruments))
        .route(
            "/catalog/instruments/{instrument_id}",
            get(catalog_instrument),
        )
        .route("/catalog/options/products", get(option_products))
        .route("/catalog/option-chain/{underlying}", get(option_chain))
        .route("/option/analytics/{underlying}", get(option_analytics))
        .route("/option/surface/{underlying}", get(option_surface))
        .route("/kline-cache/status", get(kline_cache_status))
        .route("/tick-cache/status", get(tick_cache_status))
        .route("/quote/{symbol}", get(quote))
        .route("/quotes", get(quotes))
        .route("/ticks/{symbol}", get(ticks))
        .route("/account", get(account))
        .route("/orders", get(orders))
        .route("/trades", get(trades))
        .route("/positions", get(positions))
        .route("/trading-snapshot", get(trading_snapshot))
        .route("/kline/{symbol}/{duration_ns}", get(kline))
        .route("/tasks", get(tasks))
        .route("/algos", get(algos))
        .route("/risk/status", get(risk_status))
        .route("/transfer/limits", get(transfer_limits))
        .route("/settlement", get(settlement))
        .route("/settlement/confirm-status", get(settlement_confirm_status))
        .route("/transfer/banks", get(transfer_banks))
        .route("/transfer/registration", get(transfer_registration))
        .route("/transfer/serial", get(transfer_serial))
        .route("/order", post(insert_order))
        .route("/order/{id}", delete(cancel_order))
        .route("/pre-insert", post(pre_insert))
        .route("/orders/cancel-all", post(cancel_all_orders))
        .route("/positions/flatten", post(flatten_positions))
        .route("/positions/roll", post(roll_position))
        .route("/positions/reverse", post(reverse_position))
        .route("/task/target", post(create_target_task))
        .route("/task/target/{id}", delete(delete_target_task))
        .route("/task/order", post(create_order_task))
        .route("/task/order/{id}", delete(delete_order_task))
        .route("/algo", post(create_algo_task))
        .route("/algo/{id}", delete(delete_algo_task))
        .route("/risk/rules", post(add_risk_rule).delete(clear_risk_rules))
        .route("/settlement/confirm", post(settlement_confirm))
        .route("/transfer", post(transfer_submit))
        .route("/transfer/balance", post(transfer_balance))
        .route("/stream", get(stream))
        .route("/openapi.json", get(openapi_json))
        .route("/openapi.yaml", get(openapi_yaml))
        .route("/docs", get(openapi_docs))
        .route("/docs/assets/swagger-ui.css", get(openapi_docs_css))
        .route("/docs/assets/swagger-ui-bundle.js", get(openapi_docs_js))
        .fallback(fallback)
        .layer(DefaultBodyLimit::max(2 * 1024 * 1024))
        .layer(TraceLayer::new_for_http());
    let router = if ws_path == "/stream" {
        router
    } else {
        // Custom WS paths are accepted in config; register the extra route too.
        // The default route stays available for compatibility with the C++ node.
        router.route(ws_path.as_str(), get(stream))
    };
    router
        .layer(middleware::from_fn(request_log))
        .layer(middleware::from_fn_with_state(state.clone(), route_account))
        .layer(middleware::from_fn_with_state(state.clone(), require_auth))
        .with_state(state)
}

fn build_archive_agent(tls: Option<&tqsdk_ipc::TlsOptions>) -> ureq::Agent {
    let mut builder = ureq::AgentBuilder::new()
        .timeout_connect(std::time::Duration::from_secs(2))
        .timeout_read(std::time::Duration::from_secs(15))
        .timeout_write(std::time::Duration::from_secs(5));
    if let Some(tls) = tls {
        match tls.client_config() {
            Ok(config) => {
                builder = builder.tls_config(Arc::new(config));
            }
            Err(error) => {
                tracing::warn!(%error, "archive TLS client config invalid; using defaults");
            }
        }
    }
    builder.build()
}

async fn openapi_json() -> Response {
    (
        [(header::CONTENT_TYPE, "application/json; charset=utf-8")],
        OPENAPI_JSON,
    )
        .into_response()
}

async fn openapi_yaml() -> Response {
    (
        [(header::CONTENT_TYPE, "application/yaml; charset=utf-8")],
        OPENAPI_YAML,
    )
        .into_response()
}

async fn openapi_docs() -> Response {
    (
        [(header::CONTENT_TYPE, "text/html; charset=utf-8")],
        OPENAPI_DOCS_HTML,
    )
        .into_response()
}

async fn openapi_docs_css() -> Response {
    (
        [
            (header::CONTENT_TYPE, "text/css; charset=utf-8"),
            (header::CACHE_CONTROL, "public, max-age=3600"),
        ],
        SWAGGER_UI_CSS,
    )
        .into_response()
}

async fn openapi_docs_js() -> Response {
    (
        [
            (
                header::CONTENT_TYPE,
                "application/javascript; charset=utf-8",
            ),
            (header::CACHE_CONTROL, "public, max-age=3600"),
        ],
        SWAGGER_UI_JS,
    )
        .into_response()
}

async fn healthz() -> ApiResponse {
    ok(json!({
        "ok": true,
        "package": "tqsdk-cpp",
        "version": env!("CARGO_PKG_VERSION"),
        "package_aliases": ["tqsdk-cpp", "tqsdk_cpp", "tqsdk", "tqsdkCpp"],
    }))
}

async fn capabilities() -> ApiResponse {
    ok(json!({
        "protocol": 1,
        "version": env!("CARGO_PKG_VERSION"),
        "rest": {
            "quotes": "supported",
            "klines": "supported_with_archive_fallback",
            "ticks": "supported",
            "trading": "supported",
            "pre_insert_batch": "supported",
            "risk": "supported_atomic_reservations",
            "tasks": "supported_target_order_algo",
            "transfer": "supported_idempotent_when_gateway_ctp_configured",
            "settlement": "proxied_to_gateway_account_service",
            "option_analytics": "supported",
            "option_surface": "supported",
            "kline_cache": "not_hosted_by_node",
            "tick_cache": "not_hosted_by_node"
        },
        "websocket": {
            "json": true,
            "msgpack": true,
            "snapshot": true,
            "diffs": true,
            "topics": ["account", "orders", "trades", "positions"]
        },
        "accounts": {
            "multi_account": "configured_per_account_actor",
            "selection": "?account=<id>"
        }
    }))
}

async fn readyz(State(state): State<AppState>) -> ApiResponse {
    match state.actor.read(ReadRequest::Status).await {
        Ok(body) => {
            let status = if body.get("ready").and_then(Value::as_bool).unwrap_or(false) {
                StatusCode::OK
            } else {
                StatusCode::SERVICE_UNAVAILABLE
            };
            (status, Json(body))
        }
        Err(error) => actor_error(error),
    }
}

async fn metrics(State(state): State<AppState>) -> ApiResponse {
    read(state, ReadRequest::Metrics).await
}

async fn accounts(State(state): State<AppState>) -> ApiResponse {
    read(state, ReadRequest::Accounts).await
}

async fn create_account() -> ApiResponse {
    read_only().await
}

async fn delete_account(Path(_id): Path<String>) -> ApiResponse {
    read_only().await
}

async fn portfolio(State(state): State<AppState>) -> ApiResponse {
    match state.actor.portfolio().await {
        Ok(value) => ok(value),
        Err(error) => actor_error(error),
    }
}

async fn holiday_status(State(state): State<AppState>) -> ApiResponse {
    let dates = state.catalog.holidays();
    ok(json!({
        "enabled": true,
        "loaded": !dates.is_empty(),
        "source": state.catalog.status_json()["holiday_source"],
        "dates": dates.len(),
        "version": 1,
    }))
}

async fn trading_status(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    match state.actor.read(ReadRequest::Status).await {
        Ok(body) => ok(json!({
            "phase": body["td"]["phase"],
            "trading": false,
            "expected_disconnect": body["td"]["expected_disconnect"],
            "trading_day": "",
            "session": "",
            "updated_at_ns": now_ns(),
        })),
        Err(error) => actor_error(error),
    }
}

async fn catalog_status(State(state): State<AppState>) -> ApiResponse {
    ok(state.catalog.status_json())
}

async fn catalog_instruments(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    let classes: Vec<String> = query
        .get("classes")
        .map(|value| {
            value
                .split(',')
                .map(|part| part.trim().to_ascii_lowercase())
                .filter(|part| !part.is_empty())
                .collect()
        })
        .unwrap_or_default();
    let exchange = query
        .get("exchange")
        .map(|value| value.trim().to_ascii_uppercase())
        .filter(|value| !value.is_empty());
    let product = query
        .get("product")
        .map(|value| value.trim().to_ascii_lowercase())
        .filter(|value| !value.is_empty());
    let underlying = query
        .get("underlying")
        .map(|value| value.trim().to_ascii_uppercase())
        .filter(|value| !value.is_empty());
    let q = query
        .get("q")
        .map(|value| value.trim().to_ascii_lowercase())
        .filter(|value| !value.is_empty());
    let tokens: Vec<String> = q
        .as_deref()
        .map(|value| value.split_whitespace().map(str::to_string).collect())
        .unwrap_or_default();
    let limit = query
        .get("limit")
        .and_then(|value| value.trim().parse::<usize>().ok())
        .unwrap_or(2000)
        .min(10_000);
    let offset = query
        .get("offset")
        .and_then(|value| value.trim().parse::<usize>().ok())
        .unwrap_or(0);

    let mut matched: Vec<Instrument> = state
        .catalog
        .instruments()
        .into_iter()
        .filter(|item| {
            if !classes.is_empty() {
                let class = item.class_name.to_ascii_lowercase();
                let accepted = classes.iter().any(|wanted| {
                    if wanted == "option" {
                        class.contains("option")
                    } else {
                        class == *wanted
                    }
                });
                if !accepted {
                    return false;
                }
            }
            if let Some(exchange) = exchange.as_deref()
                && item.exchange_id.to_ascii_uppercase() != exchange
            {
                return false;
            }
            if let Some(product) = product.as_deref() {
                let item_product = item.product_id.trim_end_matches("_o").to_ascii_lowercase();
                if item_product != product && item.product_id.to_ascii_lowercase() != product {
                    return false;
                }
            }
            if let Some(underlying) = underlying.as_deref()
                && item.underlying_symbol.to_ascii_uppercase() != underlying
            {
                return false;
            }
            if !tokens.is_empty() {
                let haystack = format!(
                    "{} {} {} {} {} {}",
                    item.instrument_id,
                    item.ins_id,
                    item.name,
                    item.product_id,
                    item.product_short_name,
                    item.underlying_symbol
                )
                .to_ascii_lowercase();
                if !tokens.iter().all(|token| haystack.contains(token)) {
                    return false;
                }
            }
            true
        })
        .collect();
    if let Some(q) = q.as_deref() {
        matched.sort_by(|left, right| {
            instrument_search_key(left, q).cmp(&instrument_search_key(right, q))
        });
    } else {
        matched.sort_by(|left, right| left.instrument_id.cmp(&right.instrument_id));
    }
    let count = matched.len();
    let instruments: Vec<Value> = matched
        .into_iter()
        .skip(offset)
        .take(limit)
        .map(|item| instrument_meta_value(&item))
        .collect();
    ok(json!({
        "instruments": instruments,
        "count": count,
        "catalog": state.catalog.status_json(),
    }))
}

fn instrument_search_key(item: &Instrument, query: &str) -> (u8, u8, String) {
    let id = item.instrument_id.to_ascii_lowercase();
    let class = item.class_name.to_ascii_lowercase();
    let is_option = class.contains("option");
    let is_continuous = id.starts_with("kq.");
    let class_rank = if class == "future" {
        0
    } else if is_continuous {
        1
    } else if !is_option {
        2
    } else {
        3
    };
    let product = item.product_id.trim_end_matches("_o").to_ascii_lowercase();
    let tier = if id == query {
        0
    } else if product == query && !is_option && !is_continuous {
        1
    } else if !is_continuous && !is_option && id.contains(query) {
        2
    } else if !is_continuous && product == query {
        3
    } else if !is_continuous && !is_option {
        4
    } else if is_continuous {
        5
    } else {
        6
    };
    (tier, class_rank, item.instrument_id.clone())
}

fn instrument_meta_value(item: &Instrument) -> Value {
    let mut value = serde_json::to_value(item).unwrap_or_else(|_| json!({}));
    if let Some(map) = value.as_object_mut() {
        if !map.contains_key("product") {
            map.insert("product".to_string(), json!(item.product_id));
        }
        if !map.contains_key("product_name") {
            map.insert("product_name".to_string(), json!(item.product_short_name));
        }
        if !map.contains_key("class") {
            map.insert("class".to_string(), json!(item.class_name));
        }
        if !map.contains_key("exchange_id") {
            map.insert("exchange_id".to_string(), json!(item.exchange_id));
        }
    }
    value
}

async fn catalog_instrument(State(state): State<AppState>, Path(id): Path<String>) -> ApiResponse {
    match state.catalog.instrument(&id) {
        Some(instrument) => ok(json!(instrument)),
        None => error(StatusCode::NOT_FOUND, "instrument not found"),
    }
}

#[derive(Debug, Clone)]
struct OptionPricingParams {
    spot: Option<f64>,
    rate: f64,
    dividend: f64,
    vol: f64,
    window: usize,
    model: OptionModel,
    steps: usize,
}

fn catalog_loaded(state: &AppState) -> bool {
    state
        .catalog
        .status_json()
        .get("loaded")
        .and_then(Value::as_bool)
        .unwrap_or(false)
}

fn now_secs_f64() -> f64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_secs_f64())
        .unwrap_or(0.0)
}

fn parse_f64_query(query: &HashMap<String, String>, key: &str) -> Result<Option<f64>, String> {
    match query.get(key) {
        Some(raw) if !raw.trim().is_empty() => {
            let value = raw
                .trim()
                .parse::<f64>()
                .map_err(|_| format!("invalid {key}"))?;
            if !value.is_finite() {
                return Err(format!("invalid {key}"));
            }
            Ok(Some(value))
        }
        _ => Ok(None),
    }
}

fn parse_option_params(
    query: &HashMap<String, String>,
    default_window: usize,
) -> Result<OptionPricingParams, String> {
    let spot = parse_f64_query(query, "spot")?;
    if let Some(value) = spot
        && value <= 0.0
    {
        return Err("spot must be positive".to_string());
    }
    let rate = parse_f64_query(query, "rate")?.unwrap_or(0.02);
    let dividend = parse_f64_query(query, "dividend")?.unwrap_or(0.0);
    let vol = parse_f64_query(query, "vol")?
        .or(parse_f64_query(query, "volatility")?)
        .unwrap_or(0.2);
    if vol <= 0.0 || vol > 5.0 {
        return Err("vol must be in (0, 5]".to_string());
    }
    let model = match query.get("model") {
        Some(raw) => OptionModel::parse(raw)
            .ok_or_else(|| format!("model must be 'european' or 'american', got '{raw}'"))?,
        None => OptionModel::European,
    };
    let steps = match query.get("steps") {
        Some(raw) if !raw.trim().is_empty() => raw
            .trim()
            .parse::<usize>()
            .map_err(|_| "invalid steps".to_string())?
            .clamp(10, 1000),
        _ => 120,
    };
    let window = match query.get("window") {
        Some(raw) if !raw.trim().is_empty() => raw
            .trim()
            .parse::<usize>()
            .map_err(|_| "invalid window".to_string())?
            .min(200),
        _ => default_window,
    };
    Ok(OptionPricingParams {
        spot,
        rate,
        dividend,
        vol,
        window,
        model,
        steps,
    })
}

fn normalized_product(instrument: &Instrument) -> String {
    let product = instrument.product_id.trim_end_matches("_o");
    if product.is_empty() {
        instrument.product_id.clone()
    } else {
        product.to_string()
    }
}

fn instrument_meta_json(instrument: &Instrument) -> Value {
    let name = if !instrument.name.trim().is_empty() {
        instrument.name.clone()
    } else if !instrument.product_short_name.trim().is_empty() {
        instrument.product_short_name.clone()
    } else if !instrument.ins_id.trim().is_empty() {
        instrument.ins_id.clone()
    } else {
        instrument.instrument_id.clone()
    };
    json!({
        "instrument_id": instrument.instrument_id,
        "class": instrument.class_name,
        "exchange_id": instrument.exchange_id,
        "name": name,
        "product": normalized_product(instrument),
        "product_name": instrument.product_short_name,
        "ins_id": instrument.ins_id,
        "underlying_product": instrument.underlying_product,
        "underlying_symbol": instrument.underlying_symbol,
        "option_class": instrument.option_class,
        "strike_price": instrument.strike_price.unwrap_or(0.0),
        "last_price": instrument.last_price.unwrap_or(0.0),
        "pre_volume": instrument.pre_volume.unwrap_or(0.0),
        "open_interest": instrument.open_interest.unwrap_or(0.0),
        "volume_multiple": instrument.volume_multiple.unwrap_or(0.0),
        "price_tick": instrument.price_tick.unwrap_or(0.0),
        "price_decs": instrument.price_decs,
        "expire_datetime": instrument.expire_datetime.unwrap_or(0.0),
        "expired": instrument.expired,
    })
}

fn underlying_contract_json(state: &AppState, underlying: &str, sample: &Instrument) -> Value {
    if let Some(instrument) = state.catalog.instrument(underlying) {
        instrument_meta_json(&instrument)
    } else {
        let product = normalized_product(sample);
        json!({
            "instrument_id": underlying,
            "class": "FUTURE",
            "exchange_id": sample.exchange_id,
            "name": underlying,
            "product": product,
            "product_name": sample.product_short_name,
            "underlying_symbol": "",
            "option_class": "",
            "strike_price": 0.0,
            "last_price": 0.0,
            "pre_volume": 0.0,
            "open_interest": 0.0,
            "volume_multiple": sample.volume_multiple.unwrap_or(0.0),
            "price_tick": 0.0,
            "price_decs": sample.price_decs,
            "expire_datetime": 0.0,
            "expired": false,
        })
    }
}

fn quote_price_from_map(quotes: &HashMap<String, Value>, symbol: &str) -> Option<f64> {
    quotes
        .get(symbol)
        .and_then(Value::as_object)
        .and_then(|quote| quote.get("last_price"))
        .and_then(Value::as_f64)
        .filter(|value| value.is_finite() && *value > 0.0)
}

fn quote_fallback_json(symbol: &str, price: Option<f64>) -> Value {
    json!({
        "instrument_id": symbol,
        "last_price": price,
    })
}

fn quote_for_symbol(
    quotes: &HashMap<String, Value>,
    symbol: &str,
    fallback_price: Option<f64>,
) -> Value {
    quotes
        .get(symbol)
        .cloned()
        .unwrap_or_else(|| quote_fallback_json(symbol, fallback_price))
}

async fn fetch_option_quotes(state: &AppState, symbols: &[String]) -> HashMap<String, Value> {
    let unique: Vec<String> = symbols
        .iter()
        .filter(|symbol| !symbol.is_empty())
        .cloned()
        .collect::<BTreeSet<_>>()
        .into_iter()
        .collect();
    if unique.is_empty() {
        return HashMap::new();
    }
    match state.actor.read(ReadRequest::Quotes(unique)).await {
        Ok(value) => value
            .get("quotes")
            .and_then(Value::as_object)
            .map(|quotes| {
                quotes
                    .iter()
                    .map(|(symbol, quote)| (symbol.clone(), quote.clone()))
                    .collect()
            })
            .unwrap_or_default(),
        Err(error) => {
            tracing::warn!(%error, "option quote lookup failed");
            HashMap::new()
        }
    }
}

fn option_active_contracts(options: &[Instrument], now: f64) -> Vec<Instrument> {
    let future: Vec<Instrument> = options
        .iter()
        .filter(|instrument| {
            !instrument.expired
                && instrument
                    .expire_datetime
                    .map(|expire| expire > now)
                    .unwrap_or(false)
        })
        .cloned()
        .collect();
    if !future.is_empty() {
        return future;
    }
    let active: Vec<Instrument> = options
        .iter()
        .filter(|instrument| !instrument.expired)
        .cloned()
        .collect();
    if !active.is_empty() {
        active
    } else {
        options.to_vec()
    }
}

fn option_expiry_groups(options: &[Instrument], now: f64) -> BTreeMap<i64, (f64, Vec<Instrument>)> {
    let active = option_active_contracts(options, now);
    let mut groups: BTreeMap<i64, (f64, Vec<Instrument>)> = BTreeMap::new();
    for instrument in active {
        let expire = instrument.expire_datetime.unwrap_or(0.0);
        let key = (expire * 1000.0).round() as i64;
        groups
            .entry(key)
            .or_insert_with(|| (expire, Vec::new()))
            .1
            .push(instrument);
    }
    groups
}

fn option_chain_item_json(instrument: &Instrument, quotes: &HashMap<String, Value>) -> Value {
    let mut item = instrument_meta_json(instrument);
    if let Some(object) = item.as_object_mut() {
        object.insert(
            "quote".to_string(),
            quote_for_symbol(
                quotes,
                &instrument.instrument_id,
                instrument
                    .last_price
                    .filter(|value| value.is_finite() && *value > 0.0),
            ),
        );
    }
    item
}

fn sorted_strikes(contracts: &[Instrument]) -> Vec<f64> {
    let mut strikes: Vec<f64> = contracts
        .iter()
        .filter_map(|instrument| instrument.strike_price)
        .filter(|strike| strike.is_finite() && *strike > 0.0)
        .collect();
    strikes.sort_by(|a, b| a.total_cmp(b));
    strikes.dedup_by(|a, b| (*a - *b).abs() < 1e-9);
    strikes
}

fn nearest_strike(contracts: &[Instrument], spot: f64) -> Option<f64> {
    sorted_strikes(contracts).into_iter().min_by(|a, b| {
        (a - spot)
            .abs()
            .total_cmp(&(b - spot).abs())
            .then_with(|| a.total_cmp(b))
    })
}

fn windowed_contracts(contracts: &[Instrument], spot: f64, window: usize) -> Vec<Instrument> {
    let strikes = sorted_strikes(contracts);
    if strikes.is_empty() {
        return Vec::new();
    }
    let atm_index = strikes
        .iter()
        .enumerate()
        .min_by(|(_, a), (_, b)| {
            (**a - spot)
                .abs()
                .total_cmp(&(**b - spot).abs())
                .then_with(|| {
                    let a_value = **a;
                    let b_value = **b;
                    a_value.total_cmp(&b_value)
                })
        })
        .map(|(index, _)| index)
        .unwrap_or(0);
    let allowed: BTreeSet<i64> = if window == 0 {
        strikes
            .iter()
            .map(|strike| (strike * 1_000_000.0).round() as i64)
            .collect()
    } else {
        let start = atm_index.saturating_sub(window);
        let end = (atm_index + window).min(strikes.len() - 1);
        strikes[start..=end]
            .iter()
            .map(|strike| (strike * 1_000_000.0).round() as i64)
            .collect()
    };
    let mut selected: Vec<Instrument> = contracts
        .iter()
        .filter(|instrument| {
            instrument
                .strike_price
                .map(|strike| allowed.contains(&((strike * 1_000_000.0).round() as i64)))
                .unwrap_or(false)
        })
        .cloned()
        .collect();
    selected.sort_by(|a, b| {
        let strike_order = a
            .strike_price
            .unwrap_or(0.0)
            .total_cmp(&b.strike_price.unwrap_or(0.0));
        let right_order = Right::parse(&a.option_class)
            .map(Right::as_str)
            .unwrap_or("")
            .cmp(
                Right::parse(&b.option_class)
                    .map(Right::as_str)
                    .unwrap_or(""),
            );
        strike_order
            .then(right_order)
            .then_with(|| a.instrument_id.cmp(&b.instrument_id))
    });
    selected
}

fn quote_market_price(quotes: &HashMap<String, Value>, instrument: &Instrument) -> Option<f64> {
    quote_price_from_map(quotes, &instrument.instrument_id).or_else(|| {
        instrument
            .last_price
            .filter(|value| value.is_finite() && *value > 0.0)
    })
}

fn build_option_rows(
    contracts: &[Instrument],
    quotes: &HashMap<String, Value>,
    spot: f64,
    expire_datetime: f64,
    now: f64,
    params: &OptionPricingParams,
) -> (Option<f64>, Vec<Value>) {
    let selected = windowed_contracts(contracts, spot, params.window);
    let atm = nearest_strike(&selected, spot).or_else(|| nearest_strike(contracts, spot));
    let time = option_math::time_to_expiry(expire_datetime, now);
    let mut rows = Vec::new();
    for instrument in &selected {
        let Some(right) = Right::parse(&instrument.option_class) else {
            continue;
        };
        let Some(strike) = instrument
            .strike_price
            .filter(|value| value.is_finite() && *value > 0.0)
        else {
            continue;
        };
        let market_price = quote_market_price(quotes, instrument);
        let implied = market_price.and_then(|market| {
            option_math::implied_volatility(
                params.model,
                right,
                spot,
                strike,
                params.rate,
                params.dividend,
                time,
                market,
                params.steps,
            )
        });
        let used_vol = implied.unwrap_or(params.vol);
        let theoretical = option_math::price(
            params.model,
            right,
            spot,
            strike,
            params.rate,
            params.dividend,
            used_vol,
            time,
            params.steps,
        );
        let greeks = option_math::greeks(
            params.model,
            right,
            spot,
            strike,
            params.rate,
            params.dividend,
            used_vol,
            time,
            params.steps,
        );
        let intrinsic = option_math::intrinsic(right, spot, strike);
        let time_value = theoretical - intrinsic;
        rows.push(json!({
            "instrument_id": instrument.instrument_id,
            "right": right.as_str(),
            "strike": strike,
            "time_to_expiry": time,
            "market_price": market_price,
            "implied_volatility": implied,
            "price": theoretical,
            "intrinsic": intrinsic,
            "time_value": time_value,
            "greeks": {
                "delta": greeks.delta,
                "gamma": greeks.gamma,
                "vega": greeks.vega,
                "theta": greeks.theta,
                "rho": greeks.rho,
            },
        }));
    }
    rows.sort_by(|a, b| {
        let strike_a = a["strike"].as_f64().unwrap_or(0.0);
        let strike_b = b["strike"].as_f64().unwrap_or(0.0);
        let right_a = a["right"].as_str().unwrap_or("");
        let right_b = b["right"].as_str().unwrap_or("");
        strike_a
            .total_cmp(&strike_b)
            .then_with(|| right_a.cmp(right_b))
            .then_with(|| {
                a["instrument_id"]
                    .as_str()
                    .unwrap_or("")
                    .cmp(b["instrument_id"].as_str().unwrap_or(""))
            })
    });
    (atm, rows)
}

async fn option_products(State(state): State<AppState>) -> ApiResponse {
    if !catalog_loaded(&state) {
        return error(StatusCode::SERVICE_UNAVAILABLE, "catalog is not loaded");
    }
    ok(json!({
        "products": state.catalog.option_products(),
        "catalog": state.catalog.status_json(),
    }))
}

async fn option_chain(
    State(state): State<AppState>,
    Path(underlying): Path<String>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if !catalog_loaded(&state) {
        return error(StatusCode::SERVICE_UNAVAILABLE, "catalog is not loaded");
    }
    let requested_expiry = match parse_f64_query(&query, "expire_datetime") {
        Ok(value) => value,
        Err(message) => return error(StatusCode::BAD_REQUEST, message),
    };
    let options = state.catalog.option_chain(&underlying);
    if options.is_empty() {
        return error(StatusCode::NOT_FOUND, "no option contracts for underlying");
    }
    let now = now_secs_f64();
    let groups = option_expiry_groups(&options, now);
    let selected = if let Some(requested) = requested_expiry {
        let key = (requested * 1000.0).round() as i64;
        match groups.get(&key) {
            Some((expire, contracts)) => (*expire, contracts.clone()),
            None => return error(StatusCode::NOT_FOUND, "option expiry not found"),
        }
    } else {
        match groups.iter().next() {
            Some((_, (expire, contracts))) => (*expire, contracts.clone()),
            None => return error(StatusCode::NOT_FOUND, "no option contracts for underlying"),
        }
    };
    let (expire_datetime, contracts) = selected;
    if contracts.is_empty() {
        return error(StatusCode::NOT_FOUND, "no option contracts for underlying");
    }
    let mut symbols = vec![underlying.clone()];
    symbols.extend(contracts.iter().map(|item| item.instrument_id.clone()));
    let quotes = fetch_option_quotes(&state, &symbols).await;
    let sample = &contracts[0];
    let underlying_contract = underlying_contract_json(&state, &underlying, sample);
    let underlying_price = quote_price_from_map(&quotes, &underlying).or_else(|| {
        state
            .catalog
            .instrument(&underlying)
            .and_then(|item| item.last_price)
            .filter(|value| value.is_finite() && *value > 0.0)
    });
    let underlying_quote = quote_for_symbol(&quotes, &underlying, underlying_price);
    let mut calls = Vec::new();
    let mut puts = Vec::new();
    for instrument in &contracts {
        let item = option_chain_item_json(instrument, &quotes);
        if instrument.option_class.eq_ignore_ascii_case("PUT") {
            puts.push(item);
        } else if instrument.option_class.eq_ignore_ascii_case("CALL") {
            calls.push(item);
        }
    }
    let by_strike = |a: &Value, b: &Value| {
        a["strike_price"]
            .as_f64()
            .unwrap_or(0.0)
            .total_cmp(&b["strike_price"].as_f64().unwrap_or(0.0))
            .then_with(|| {
                a["instrument_id"]
                    .as_str()
                    .unwrap_or("")
                    .cmp(b["instrument_id"].as_str().unwrap_or(""))
            })
    };
    calls.sort_by(by_strike);
    puts.sort_by(by_strike);
    ok(json!({
        "underlying": underlying,
        "underlying_symbol": underlying,
        "underlying_contract": underlying_contract,
        "underlying_quote": underlying_quote,
        "expire_datetime": expire_datetime,
        "product": normalized_product(sample),
        "product_name": sample.product_short_name,
        "calls": calls,
        "puts": puts,
    }))
}

async fn option_analytics(
    State(state): State<AppState>,
    Path(underlying): Path<String>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if !catalog_loaded(&state) {
        return error(StatusCode::SERVICE_UNAVAILABLE, "catalog is not loaded");
    }
    let params = match parse_option_params(&query, 20) {
        Ok(params) => params,
        Err(message) => return error(StatusCode::BAD_REQUEST, message),
    };
    let options = state.catalog.option_chain(&underlying);
    if options.is_empty() {
        return error(StatusCode::NOT_FOUND, "no option contracts for underlying");
    }
    let now = now_secs_f64();
    let groups = option_expiry_groups(&options, now);
    let Some((_, (expire_datetime, contracts))) = groups.iter().next() else {
        return error(StatusCode::NOT_FOUND, "no option contracts for underlying");
    };
    let expire_datetime = *expire_datetime;
    let contracts = contracts.clone();
    if contracts.is_empty() {
        return error(StatusCode::NOT_FOUND, "no option contracts for underlying");
    }
    let mut symbols = vec![underlying.clone()];
    symbols.extend(contracts.iter().map(|item| item.instrument_id.clone()));
    let quotes = fetch_option_quotes(&state, &symbols).await;
    let spot = params
        .spot
        .or_else(|| quote_price_from_map(&quotes, &underlying))
        .or_else(|| {
            state
                .catalog
                .instrument(&underlying)
                .and_then(|item| item.last_price)
                .filter(|value| value.is_finite() && *value > 0.0)
        });
    let Some(spot) = spot else {
        return error(
            StatusCode::BAD_REQUEST,
            "spot price unavailable; pass ?spot=<price>",
        );
    };
    let input = contracts.clone();
    let params_for_task = params.clone();
    let quotes_for_task = quotes.clone();
    let underlying_for_task = underlying.clone();
    let result = tokio::task::spawn_blocking(move || {
        let (atm, rows) = build_option_rows(
            &input,
            &quotes_for_task,
            spot,
            expire_datetime,
            now,
            &params_for_task,
        );
        let time = option_math::time_to_expiry(expire_datetime, now);
        json!({
            "underlying": underlying_for_task,
            "spot": spot,
            "expire_datetime": expire_datetime,
            "time_to_expiry": time,
            "rate": params_for_task.rate,
            "dividend": params_for_task.dividend,
            "vol": params_for_task.vol,
            "model": params_for_task.model.as_str(),
            "steps": params_for_task.steps,
            "atm_strike": atm,
            "rows": rows,
        })
    })
    .await;
    match result {
        Ok(value) => ok(value),
        Err(join_error) => error(
            StatusCode::INTERNAL_SERVER_ERROR,
            format!("option analytics task failed: {join_error}"),
        ),
    }
}

async fn option_surface(
    State(state): State<AppState>,
    Path(underlying): Path<String>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if !catalog_loaded(&state) {
        return error(StatusCode::SERVICE_UNAVAILABLE, "catalog is not loaded");
    }
    let params = match parse_option_params(&query, 5) {
        Ok(params) => params,
        Err(message) => return error(StatusCode::BAD_REQUEST, message),
    };
    let options = state.catalog.option_chain(&underlying);
    if options.is_empty() {
        return error(StatusCode::NOT_FOUND, "no option contracts for underlying");
    }
    let now = now_secs_f64();
    let groups = option_expiry_groups(&options, now);
    if groups.is_empty() {
        return error(StatusCode::NOT_FOUND, "no option contracts for underlying");
    }
    let mut symbols = vec![underlying.clone()];
    for (_, contracts) in groups.values() {
        symbols.extend(contracts.iter().map(|item| item.instrument_id.clone()));
    }
    let quotes = fetch_option_quotes(&state, &symbols).await;
    let spot = params
        .spot
        .or_else(|| quote_price_from_map(&quotes, &underlying))
        .or_else(|| {
            state
                .catalog
                .instrument(&underlying)
                .and_then(|item| item.last_price)
                .filter(|value| value.is_finite() && *value > 0.0)
        });
    let Some(spot) = spot else {
        return error(
            StatusCode::BAD_REQUEST,
            "spot price unavailable; pass ?spot=<price>",
        );
    };
    let params_for_task = params.clone();
    let quotes_for_task = quotes.clone();
    let underlying_for_task = underlying.clone();
    let groups_for_task = groups;
    let result = tokio::task::spawn_blocking(move || {
        let mut expiries = Vec::new();
        for (_, (expire_datetime, contracts)) in groups_for_task {
            let (atm, rows) = build_option_rows(
                &contracts,
                &quotes_for_task,
                spot,
                expire_datetime,
                now,
                &params_for_task,
            );
            if rows.is_empty() {
                continue;
            }
            let time = option_math::time_to_expiry(expire_datetime, now);
            expiries.push(json!({
                "expire_datetime": expire_datetime,
                "time_to_expiry": time,
                "atm_strike": atm,
                "rows": rows,
            }));
        }
        json!({
            "underlying": underlying_for_task,
            "spot": spot,
            "rate": params_for_task.rate,
            "dividend": params_for_task.dividend,
            "model": params_for_task.model.as_str(),
            "steps": params_for_task.steps,
            "expiries": expiries,
        })
    })
    .await;
    match result {
        Ok(value) => {
            if value
                .get("expiries")
                .and_then(Value::as_array)
                .is_some_and(|list| list.is_empty())
            {
                error(
                    StatusCode::NOT_FOUND,
                    "no priced option contracts for underlying",
                )
            } else {
                ok(value)
            }
        }
        Err(join_error) => error(
            StatusCode::INTERNAL_SERVER_ERROR,
            format!("option surface task failed: {join_error}"),
        ),
    }
}

async fn kline_cache_status() -> ApiResponse {
    ok(json!({"enabled": false}))
}

async fn tick_cache_status() -> ApiResponse {
    ok(json!({"enabled": false, "ready": false}))
}

async fn quote(State(state): State<AppState>, Path(symbol): Path<String>) -> ApiResponse {
    read(state, ReadRequest::Quote(symbol)).await
}

async fn quotes(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    let symbols: Vec<String> = query
        .get("symbols")
        .map(String::as_str)
        .unwrap_or("")
        .split(',')
        .filter(|symbol| !symbol.is_empty())
        .take(500)
        .map(ToString::to_string)
        .collect();
    read(state, ReadRequest::Quotes(symbols)).await
}

async fn ticks(
    State(state): State<AppState>,
    Path(symbol): Path<String>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    let limit = query
        .get("limit")
        .and_then(|value| value.parse::<usize>().ok())
        .unwrap_or(200)
        .min(20_000);
    read(state, ReadRequest::Ticks(symbol, limit)).await
}

async fn account(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    read(state, ReadRequest::Account).await
}

async fn orders(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    read(state, ReadRequest::Orders).await
}

async fn trades(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    read(state, ReadRequest::Trades).await
}

async fn positions(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    read(state, ReadRequest::Positions).await
}

async fn trading_snapshot(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    read(state, ReadRequest::TradingSnapshot).await
}

async fn kline(
    State(state): State<AppState>,
    Path((symbol, duration_ns)): Path<(String, i64)>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    let width = query
        .get("width")
        .and_then(|value| value.parse::<usize>().ok())
        .unwrap_or(200)
        .clamp(200, 5000);
    let limit = query
        .get("limit")
        .and_then(|value| value.parse::<usize>().ok())
        .unwrap_or(width)
        .clamp(1, 5000);
    if let Some(before) = query.get("before") {
        let before_ns = match before.parse::<i64>() {
            Ok(value) if value > 0 => value,
            _ => return error(StatusCode::BAD_REQUEST, "invalid before"),
        };
        return archive_kline(&state, symbol, duration_ns, before_ns, limit).await;
    }
    read(
        state,
        ReadRequest::Kline {
            symbol,
            duration_ns,
            width,
            limit,
        },
    )
    .await
}

async fn archive_kline(
    state: &AppState,
    symbol: String,
    duration_ns: i64,
    before_ns: i64,
    limit: usize,
) -> ApiResponse {
    let base = state.archive_url.trim_end_matches('/').to_string();
    let url = format!(
        "{base}/v1/klines?symbol={}&duration_ns={duration_ns}&before_ns={before_ns}&limit={limit}",
        query_encode(&symbol)
    );
    let token = state.archive_token.clone();
    let agent = state.archive_agent.clone();
    let result = tokio::task::spawn_blocking(move || -> Result<Value, String> {
        let mut request = agent.get(&url);
        if let Some(token) = token.filter(|value| !value.is_empty()) {
            request = request.set("Authorization", &format!("Bearer {token}"));
        }
        let response = match request.call() {
            Ok(response) => response,
            Err(ureq::Error::Status(code, response)) => {
                let mut body = String::new();
                let _ = response
                    .into_reader()
                    .take(64 * 1024)
                    .read_to_string(&mut body);
                return Err(format!("archive HTTP {code}: {}", body.trim()));
            }
            Err(error) => return Err(format!("archive request failed: {error}")),
        };
        let mut text = String::new();
        response
            .into_reader()
            .take(16 * 1024 * 1024)
            .read_to_string(&mut text)
            .map_err(|error| format!("archive body: {error}"))?;
        let value: Value =
            serde_json::from_str(&text).map_err(|error| format!("archive JSON: {error}"))?;
        if !value.get("bars").is_some_and(Value::is_array) {
            return Err("archive response has no bars".to_string());
        }
        Ok(value)
    })
    .await;
    match result {
        Ok(Ok(value)) => ok(value),
        Ok(Err(message)) => error(StatusCode::BAD_GATEWAY, message),
        Err(join_error) => error(
            StatusCode::BAD_GATEWAY,
            format!("archive task failed: {join_error}"),
        ),
    }
}

fn query_encode(value: &str) -> String {
    let mut output = String::with_capacity(value.len());
    for byte in value.bytes() {
        match byte {
            b'A'..=b'Z' | b'a'..=b'z' | b'0'..=b'9' | b'-' | b'.' | b'_' | b'~' => {
                output.push(byte as char);
            }
            _ => output.push_str(&format!("%{byte:02X}")),
        }
    }
    output
}

async fn insert_order(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
    payload: Result<Json<InsertOrderRequest>, JsonRejection>,
) -> ApiResponse {
    let request = match json_payload(payload) {
        Ok(value) => value,
        Err(response) => return response,
    };
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    trade_result(state.trading.insert(request).await)
}

async fn cancel_order(
    State(state): State<AppState>,
    Path(order_id): Path<String>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    trade_result(state.trading.cancel(order_id).await)
}

async fn pre_insert(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
    payload: Result<Json<InsertOrderRequest>, JsonRejection>,
) -> ApiResponse {
    let request = match json_payload(payload) {
        Ok(value) => value,
        Err(response) => return response,
    };
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    match state.trading.pre_insert(request).await {
        Ok(value) => ok(json!([value])),
        Err(TradeError::Actor(error)) => actor_error(error),
        Err(TradeError::BadRequest(message)) => error(StatusCode::BAD_REQUEST, message),
    }
}

async fn cancel_all_orders(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    trade_result(state.trading.cancel_all().await)
}

async fn flatten_positions(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
    payload: Result<Json<FlattenRequest>, JsonRejection>,
) -> ApiResponse {
    let request = match json_payload(payload) {
        Ok(value) => value,
        Err(response) => return response,
    };
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    trade_result(state.trading.flatten(request).await)
}

async fn roll_position(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
    payload: Result<Json<RollRequest>, JsonRejection>,
) -> ApiResponse {
    let request = match json_payload(payload) {
        Ok(value) => value,
        Err(response) => return response,
    };
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    trade_result(state.trading.roll(request).await)
}

async fn reverse_position(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
    payload: Result<Json<ReverseRequest>, JsonRejection>,
) -> ApiResponse {
    let request = match json_payload(payload) {
        Ok(value) => value,
        Err(response) => return response,
    };
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    trade_result(state.trading.reverse(request).await)
}

fn json_payload<T>(payload: Result<Json<T>, JsonRejection>) -> Result<T, ApiResponse> {
    payload
        .map(|Json(value)| value)
        .map_err(|rejection| error(StatusCode::BAD_REQUEST, rejection.body_text()))
}

fn trade_result(result: Result<Value, TradeError>) -> ApiResponse {
    match result {
        Ok(value) => ok(value),
        Err(TradeError::Actor(error)) => actor_error(error),
        Err(TradeError::BadRequest(message)) => error(StatusCode::BAD_REQUEST, message),
    }
}

async fn tasks(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    task_result(state.tasks.list().await)
}

async fn algos(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    task_result(state.tasks.list_algos().await)
}

async fn create_target_task(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
    payload: Result<Json<TargetTaskRequest>, JsonRejection>,
) -> ApiResponse {
    let request = match json_payload(payload) {
        Ok(value) => value,
        Err(response) => return response,
    };
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    task_result(state.tasks.create_target(request).await)
}

async fn delete_target_task(
    State(state): State<AppState>,
    Path(id): Path<String>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    task_result(state.tasks.delete_target(id).await)
}

async fn create_order_task(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
    payload: Result<Json<OrderTaskRequest>, JsonRejection>,
) -> ApiResponse {
    let request = match json_payload(payload) {
        Ok(value) => value,
        Err(response) => return response,
    };
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    task_result(state.tasks.create_order(request).await)
}

async fn delete_order_task(
    State(state): State<AppState>,
    Path(id): Path<String>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    task_result(state.tasks.delete_order(id).await)
}

async fn create_algo_task(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
    payload: Result<Json<AlgoTaskRequest>, JsonRejection>,
) -> ApiResponse {
    let request = match json_payload(payload) {
        Ok(value) => value,
        Err(response) => return response,
    };
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    task_result(state.tasks.create_algo(request).await)
}

async fn delete_algo_task(
    State(state): State<AppState>,
    Path(id): Path<String>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    task_result(state.tasks.delete_algo(id).await)
}

fn task_result(result: Result<Value, TaskError>) -> ApiResponse {
    match result {
        Ok(value) => ok(value),
        Err(TaskError::NotFound(message)) => error(StatusCode::NOT_FOUND, message),
        Err(TaskError::BadRequest(message)) => error(StatusCode::BAD_REQUEST, message),
        Err(TaskError::Unavailable) => {
            error(StatusCode::SERVICE_UNAVAILABLE, "task manager unavailable")
        }
    }
}

async fn risk_status(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    read(state, ReadRequest::RiskStatus).await
}

async fn add_risk_rule(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
    payload: Result<Json<RiskRuleSpec>, JsonRejection>,
) -> ApiResponse {
    let spec = match json_payload(payload) {
        Ok(value) => value,
        Err(response) => return response,
    };
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    let kind = spec.kind.map(|kind| kind.as_str()).unwrap_or("UNKNOWN");
    match state.actor.risk_add(spec).await {
        Ok(Ok(rules)) => ok(json!({"success": true, "type": kind, "rules": rules})),
        Ok(Err(message)) => error(StatusCode::BAD_REQUEST, message),
        Err(error) => actor_error(error),
    }
}

async fn clear_risk_rules(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    match state.actor.risk_clear().await {
        Ok(rules) => ok(json!({"success": true, "rules": rules})),
        Err(error) => actor_error(error),
    }
}

fn current_account_id() -> String {
    CURRENT_ACCOUNT.try_with(Clone::clone).unwrap_or_default()
}

fn transfer_day_key() -> String {
    let days = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_secs() / 86_400)
        .unwrap_or(0);
    format!("utc-day-{days}")
}

async fn transfer_limits(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    let account = current_account_id();
    let day = transfer_day_key();
    let daily_used = state.transfers.lock().await.daily_used(&account, &day);
    ok(json!({
        "max_amount": env_limit("TQSDK_TRANSFER_MAX_AMOUNT"),
        "daily_limit": env_limit("TQSDK_TRANSFER_DAILY_LIMIT"),
        "daily_used": daily_used,
    }))
}

async fn settlement(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    let trading_day = query.get("trading_day").cloned().unwrap_or_default();
    ctp_service(
        &state,
        "settlement.query",
        json!({"trading_day": trading_day}),
    )
    .await
}

async fn settlement_confirm_status(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    let trading_day = query.get("trading_day").cloned().unwrap_or_default();
    ctp_service(
        &state,
        "settlement.confirm_status",
        json!({"trading_day": trading_day}),
    )
    .await
}

async fn settlement_confirm(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
    payload: Result<Json<SettlementConfirmRequest>, JsonRejection>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    let request = match json_payload(payload) {
        Ok(value) => value,
        Err(response) => return response,
    };
    ctp_service(
        &state,
        "settlement.confirm",
        json!({"trading_day": request.trading_day}),
    )
    .await
}

async fn transfer_banks(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    ctp_service(&state, "transfer.banks", json!({})).await
}

async fn transfer_registration(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    ctp_service(
        &state,
        "transfer.registration",
        json!({"bank_id": query.get("bank_id").cloned().unwrap_or_default()}),
    )
    .await
}

async fn transfer_serial(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    ctp_service(
        &state,
        "transfer.serial",
        json!({"bank_id": query.get("bank_id").cloned().unwrap_or_default()}),
    )
    .await
}

async fn transfer_balance(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
    payload: Result<Json<BankBalanceRequest>, JsonRejection>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    let request = match json_payload(payload) {
        Ok(value) => value,
        Err(response) => return response,
    };
    ctp_service(
        &state,
        "transfer.bank_balance",
        json!({
            "bank_id": request.bank_id,
            "bank_branch_id": request.bank_branch_id,
            "bank_account": request.bank_account,
            "bank_password": request.bank_password,
            "id_card_type": request.id_card_type,
            "id_card_no": request.id_card_no,
            "customer_name": request.customer_name,
            "currency_id": request.currency_id,
        }),
    )
    .await
}

async fn transfer_submit(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
    payload: Result<Json<TransferRequest>, JsonRejection>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    let request = match json_payload(payload) {
        Ok(value) => value,
        Err(response) => return response,
    };
    if request.idempotency_key.is_empty() || request.idempotency_key.len() > 128 {
        return error(
            StatusCode::BAD_REQUEST,
            "idempotency_key is required (1-128 chars)",
        );
    }
    if !request.amount.is_finite() || request.amount <= 0.0 {
        return error(StatusCode::BAD_REQUEST, "amount must be positive");
    }
    if request.bank_id.is_empty()
        || request.bank_account.is_empty()
        || request.bank_password.is_empty()
    {
        return error(
            StatusCode::BAD_REQUEST,
            "bank_id, bank_account and bank_password are required",
        );
    }
    let account = current_account_id();
    let day = transfer_day_key();
    let fingerprint = transfer_fingerprint(&request);
    // Hold the per-process book across the async service call so concurrent
    // requests sharing an idempotency key cannot submit a duplicate transfer.
    let mut book = state.transfers.lock().await;
    let key = transfer_record_key(&account, &request.idempotency_key);
    if let Some(existing) = book.records.get(&key) {
        if existing.fingerprint != fingerprint {
            return error(
                StatusCode::CONFLICT,
                "idempotency_key was already used with different parameters",
            );
        }
        return ok(existing.response.clone());
    }
    let max_amount = env_limit("TQSDK_TRANSFER_MAX_AMOUNT");
    if max_amount > 0.0 && request.amount > max_amount {
        return error(StatusCode::BAD_REQUEST, "amount exceeds max_amount");
    }
    let daily_limit = env_limit("TQSDK_TRANSFER_DAILY_LIMIT");
    let day_key = transfer_daily_key(&account, &day);
    let used = book.daily.get(&day_key).copied().unwrap_or(0.0);
    if daily_limit > 0.0 && used + request.amount > daily_limit {
        return error(StatusCode::BAD_REQUEST, "daily transfer limit exceeded");
    }
    match ctp_service_value(
        &state,
        "transfer.submit",
        json!({
            "direction": request.direction.as_str(),
            "bank_id": request.bank_id,
            "bank_branch_id": request.bank_branch_id,
            "bank_account": request.bank_account,
            "bank_password": request.bank_password,
            "amount": request.amount,
            "customer_name": request.customer_name,
            "id_card_type": request.id_card_type,
            "id_card_no": request.id_card_no,
            "currency_id": request.currency_id,
        }),
    )
    .await
    {
        Ok(mut value) => {
            value["idempotency_key"] = json!(request.idempotency_key);
            let account_prefix = format!("{account}\u{1f}");
            book.daily.retain(|entry_key, _| {
                !entry_key.starts_with(&account_prefix) || entry_key == &day_key
            });
            *book.daily.entry(day_key).or_insert(0.0) += request.amount;
            book.records.insert(
                key,
                TransferRecord {
                    fingerprint,
                    response: sanitize_transfer_value(&value),
                },
            );
            book.persist();
            ok(value)
        }
        Err(message) => error(StatusCode::BAD_GATEWAY, message),
    }
}

async fn ctp_service(state: &AppState, method: &str, params: Value) -> ApiResponse {
    match ctp_service_value(state, method, params).await {
        Ok(value) => ok(value),
        Err(message) => error(StatusCode::BAD_GATEWAY, message),
    }
}

async fn ctp_service_value(state: &AppState, method: &str, params: Value) -> Result<Value, String> {
    state.trading.service(method, params).await
}

async fn read_only() -> ApiResponse {
    error(StatusCode::NOT_IMPLEMENTED, "phase 1 node is read-only")
}

async fn stream(
    websocket: Result<WebSocketUpgrade, WebSocketUpgradeRejection>,
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> Response {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response.into_response();
    }
    let account = query
        .get("account")
        .cloned()
        .unwrap_or_else(|| state.actor.settings().primary_account.clone());
    let actor = state.actor.account(&account);
    match websocket {
        Ok(websocket) => websocket
            .on_upgrade(move |socket| ws::handle_ws(actor, socket, query))
            .into_response(),
        Err(_) => error(StatusCode::UPGRADE_REQUIRED, "websocket upgrade required").into_response(),
    }
}

async fn fallback(method: Method) -> ApiResponse {
    if method == Method::POST || method == Method::DELETE || method == Method::PUT {
        read_only().await
    } else {
        error(StatusCode::NOT_FOUND, "not found")
    }
}

async fn read(state: AppState, request: ReadRequest) -> ApiResponse {
    match state.actor.read(request).await {
        Ok(body) => (StatusCode::OK, Json(body)),
        Err(error) => actor_error(error),
    }
}

fn actor_error(failure: ActorError) -> ApiResponse {
    error(StatusCode::SERVICE_UNAVAILABLE, failure.to_string())
}

fn validate_account(query: &HashMap<String, String>, actor: &ActorHandle) -> Option<ApiResponse> {
    let account = query.get("account").map(String::as_str).unwrap_or("");
    if account.is_empty() || actor.has_account(account) {
        return None;
    }
    Some((
        StatusCode::NOT_FOUND,
        Json(json!({"account": account, "error": "account not found"})),
    ))
}

fn env_limit(name: &str) -> f64 {
    std::env::var(name)
        .ok()
        .and_then(|value| value.parse::<f64>().ok())
        .filter(|value| value.is_finite() && *value > 0.0)
        .unwrap_or(0.0)
}

fn ok(body: Value) -> ApiResponse {
    (StatusCode::OK, Json(body))
}

fn error(status: StatusCode, message: impl Into<String>) -> ApiResponse {
    (status, Json(json!({"error": message.into()})))
}

pub fn now_ns() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_nanos() as i64)
        .unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::trading::TransferDirection;

    fn request(amount: f64) -> TransferRequest {
        TransferRequest {
            direction: TransferDirection::BankToFuture,
            bank_id: "B1".to_string(),
            bank_branch_id: "00".to_string(),
            bank_account: "6222000011112222".to_string(),
            bank_password: "bank-secret".to_string(),
            amount,
            customer_name: "Test".to_string(),
            id_card_type: "1".to_string(),
            id_card_no: "110101199001011234".to_string(),
            currency_id: "CNY".to_string(),
            idempotency_key: "transfer-key-1".to_string(),
        }
    }

    #[test]
    fn transfer_book_persists_idempotency_without_secrets() {
        let stamp = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .expect("clock")
            .as_nanos();
        let dir = std::env::temp_dir().join(format!(
            "tqsdk-transfer-book-{}-{stamp}",
            std::process::id()
        ));
        std::fs::create_dir_all(&dir).expect("dir");
        let path = dir.join("transfer_book.json");
        let first = request(1200.0);
        let fingerprint = transfer_fingerprint(&first);
        assert_eq!(fingerprint, transfer_fingerprint(&request(1200.0)));
        assert_ne!(fingerprint, transfer_fingerprint(&request(1201.0)));

        let mut book = TransferBook::with_store(Some(path.clone()));
        book.records.insert(
            transfer_record_key("default", "transfer-key-1"),
            TransferRecord {
                fingerprint: fingerprint.clone(),
                response: sanitize_transfer_value(&json!({
                    "ok": true,
                    "bank_password": "bank-secret",
                    "nested": {"id_card_no": "110101199001011234", "amount": 1200.0}
                })),
            },
        );
        book.daily
            .insert(transfer_daily_key("default", "utc-day-1"), 1200.0);
        book.persist();

        let text = std::fs::read_to_string(&path).expect("persisted file");
        assert!(!text.contains("bank-secret"), "{text}");
        assert!(!text.contains("110101199001011234"), "{text}");
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            let mode = std::fs::metadata(&path)
                .expect("metadata")
                .permissions()
                .mode()
                & 0o777;
            assert_eq!(mode, 0o600);
        }

        let reloaded = TransferBook::with_store(Some(path));
        assert_eq!(reloaded.record_count(), 1);
        assert_eq!(reloaded.daily_used("default", "utc-day-1"), 1200.0);
        let record = reloaded
            .records
            .get(&transfer_record_key("default", "transfer-key-1"))
            .expect("record");
        assert_eq!(record.fingerprint, fingerprint);
        assert_eq!(record.response["ok"], true);
        assert!(record.response["nested"].get("id_card_no").is_none());
        let _ = std::fs::remove_dir_all(&dir);
    }
}
