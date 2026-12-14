use std::collections::{BTreeMap, HashMap};
use std::io::{self, Read};
use std::sync::Arc;
use std::time::{SystemTime, UNIX_EPOCH};

use axum::extract::Request;
use axum::extract::rejection::JsonRejection;
use axum::extract::ws::{WebSocketUpgrade, rejection::WebSocketUpgradeRejection};
use axum::extract::{DefaultBodyLimit, Path, Query, State};
use axum::http::{Method, StatusCode};
use axum::middleware::{self, Next};
use axum::response::{IntoResponse, Response};
use axum::routing::{delete, get, post};
use axum::{Json, Router};
use serde_json::{Value, json};
use tokio::net::TcpListener;
use tower_http::trace::TraceLayer;
use tqsdk_catalog::Catalog;

use crate::actor::{ActorError, ActorHandle, CURRENT_ACCOUNT, ReadRequest};
use crate::risk::RiskRuleSpec;
use crate::tasks::{AlgoTaskRequest, OrderTaskRequest, TargetTaskRequest, TaskError, TaskManager};
use crate::trading::{
    BankBalanceRequest, FlattenRequest, InsertOrderRequest, ReverseRequest, RollRequest,
    SettlementConfirmRequest, TradeError, TradingService, TransferRequest,
};
use crate::ws;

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

#[derive(Default)]
pub struct TransferBook {
    records: BTreeMap<(String, String), TransferRecord>,
    daily: BTreeMap<(String, String), f64>,
}

struct TransferRecord {
    fingerprint: String,
    response: Value,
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
    if request.uri().path() == "/healthz" {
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
        transfers: Arc::new(tokio::sync::Mutex::new(TransferBook::default())),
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
            "option_analytics": "unsupported",
            "option_surface": "unsupported",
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

async fn catalog_instruments(State(state): State<AppState>) -> ApiResponse {
    ok(json!({"instruments": state.catalog.instruments()}))
}

async fn catalog_instrument(State(state): State<AppState>, Path(id): Path<String>) -> ApiResponse {
    match state.catalog.instrument(&id) {
        Some(instrument) => ok(json!(instrument)),
        None => error(StatusCode::NOT_FOUND, "instrument not found"),
    }
}

async fn option_products(State(state): State<AppState>) -> ApiResponse {
    ok(json!({"products": state.catalog.option_products()}))
}

async fn option_chain(
    State(state): State<AppState>,
    Path(underlying): Path<String>,
) -> ApiResponse {
    ok(json!({
        "underlying_symbol": underlying,
        "options": state.catalog.option_chain(&underlying),
    }))
}

async fn option_analytics(Path(_underlying): Path<String>) -> ApiResponse {
    error(
        StatusCode::NOT_IMPLEMENTED,
        "option analytics is not implemented",
    )
}

async fn option_surface(Path(_underlying): Path<String>) -> ApiResponse {
    error(
        StatusCode::NOT_IMPLEMENTED,
        "option surface is not implemented",
    )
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
    let daily_used = state
        .transfers
        .lock()
        .await
        .daily
        .get(&(account, day))
        .copied()
        .unwrap_or(0.0);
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
    let fingerprint = json!({
        "direction": request.direction.as_str(),
        "bank_id": request.bank_id,
        "bank_branch_id": request.bank_branch_id,
        "bank_account": request.bank_account,
        "amount": request.amount,
        "customer_name": request.customer_name,
        "id_card_type": request.id_card_type,
        "id_card_no": request.id_card_no,
        "currency_id": request.currency_id,
    })
    .to_string();
    // Hold the per-process book across the async service call so concurrent
    // requests sharing an idempotency key cannot submit a duplicate transfer.
    let mut book = state.transfers.lock().await;
    let key = (account.clone(), request.idempotency_key.clone());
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
    let used = book
        .daily
        .get(&(account.clone(), day.clone()))
        .copied()
        .unwrap_or(0.0);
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
            book.daily.retain(|(entry_account, entry_day), _| {
                entry_account != &account || entry_day == &day
            });
            *book
                .daily
                .entry((account.clone(), day.clone()))
                .or_insert(0.0) += request.amount;
            book.records.insert(
                key,
                TransferRecord {
                    fingerprint,
                    response: value.clone(),
                },
            );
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
