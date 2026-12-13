use std::collections::HashMap;
use std::io;
use std::time::{SystemTime, UNIX_EPOCH};

use axum::extract::ws::{WebSocketUpgrade, rejection::WebSocketUpgradeRejection};
use axum::extract::{Path, Query, State};
use axum::http::{Method, StatusCode};
use axum::response::{IntoResponse, Response};
use axum::routing::{delete, get, post};
use axum::{Json, Router};
use serde_json::{Value, json};
use tokio::net::TcpListener;
use tower_http::trace::TraceLayer;

use crate::actor::{ActorError, ActorHandle, ReadRequest};
use crate::ws;

#[derive(Clone)]
pub struct AppState {
    pub actor: ActorHandle,
}

type ApiResponse = (StatusCode, Json<Value>);

pub async fn serve(actor: ActorHandle) -> io::Result<()> {
    let settings = actor.settings();
    let listener = TcpListener::bind((settings.bind.as_str(), settings.port)).await?;
    tracing::info!(
        bind = %settings.bind,
        port = listener.local_addr()?.port(),
        ws = %settings.ws_path,
        "http/ws server listening"
    );
    serve_listener(actor, listener).await
}

pub async fn serve_listener(actor: ActorHandle, listener: TcpListener) -> io::Result<()> {
    axum::serve(listener, app(actor)).await?;
    Ok(())
}

fn app(actor: ActorHandle) -> Router {
    let state = AppState { actor };
    let ws_path = state.actor.settings().ws_path.clone();
    let router = Router::new()
        .route("/healthz", get(healthz))
        .route("/readyz", get(readyz))
        .route("/metrics", get(metrics))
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
        .route("/settlement", get(service_not_supported))
        .route("/settlement/confirm-status", get(service_not_supported))
        .route("/transfer/banks", get(service_not_supported))
        .route("/transfer/registration", get(service_not_supported))
        .route("/transfer/serial", get(service_not_supported))
        .route("/order", post(read_only))
        .route("/order/{id}", delete(read_only))
        .route("/pre-insert", post(read_only))
        .route("/orders/cancel-all", post(read_only))
        .route("/positions/flatten", post(read_only))
        .route("/positions/roll", post(read_only))
        .route("/positions/reverse", post(read_only))
        .route("/task/target", post(read_only))
        .route("/task/target/{id}", delete(read_only))
        .route("/task/order", post(read_only))
        .route("/task/order/{id}", delete(read_only))
        .route("/algo", post(read_only))
        .route("/algo/{id}", delete(read_only))
        .route("/risk/rules", post(read_only).delete(read_only))
        .route("/settlement/confirm", post(read_only))
        .route("/transfer", post(read_only))
        .route("/transfer/balance", post(read_only))
        .route("/stream", get(stream))
        .fallback(fallback)
        .layer(TraceLayer::new_for_http());
    let router = if ws_path == "/stream" {
        router
    } else {
        // Custom WS paths are accepted in config; register the extra route too.
        // The default route stays available for compatibility with the C++ node.
        router.route(Box::leak(ws_path.clone().into_boxed_str()), get(stream))
    };
    router.with_state(state)
}

async fn healthz() -> ApiResponse {
    ok(json!({
        "ok": true,
        "package": "tqsdk-cpp",
        "version": "0.5.1",
        "package_aliases": ["tqsdk-cpp", "tqsdk_cpp", "tqsdk", "tqsdkCpp"],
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
    read(state, ReadRequest::Portfolio).await
}

async fn holiday_status() -> ApiResponse {
    ok(json!({"enabled": true, "loaded": false, "source": "", "dates": 0, "version": 0}))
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

async fn catalog_status() -> ApiResponse {
    error(
        StatusCode::SERVICE_UNAVAILABLE,
        "instrument catalog is not loaded",
    )
}

async fn catalog_instruments() -> ApiResponse {
    catalog_status().await
}

async fn catalog_instrument(Path(_id): Path<String>) -> ApiResponse {
    catalog_status().await
}

async fn option_products() -> ApiResponse {
    catalog_status().await
}

async fn option_chain(Path(_underlying): Path<String>) -> ApiResponse {
    catalog_status().await
}

async fn option_analytics(Path(_underlying): Path<String>) -> ApiResponse {
    catalog_status().await
}

async fn option_surface(Path(_underlying): Path<String>) -> ApiResponse {
    catalog_status().await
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
    if query.contains_key("before") {
        return error(
            StatusCode::SERVICE_UNAVAILABLE,
            "kline history is not available in phase 1",
        );
    }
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

async fn tasks(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    ok(json!({
        "account": state.actor.settings().primary_account,
        "targets": [],
        "orders": [],
        "algos": [],
    }))
}

async fn algos(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    ok(json!({"account": state.actor.settings().primary_account, "algos": []}))
}

async fn risk_status() -> ApiResponse {
    ok(json!({"rules": 0}))
}

async fn transfer_limits(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    ok(json!({"max_amount": 0.0, "daily_limit": 0.0, "daily_used": 0.0}))
}

async fn service_not_supported(
    State(state): State<AppState>,
    Query(query): Query<HashMap<String, String>>,
) -> ApiResponse {
    if let Some(response) = validate_account(&query, &state.actor) {
        return response;
    }
    error(StatusCode::BAD_GATEWAY, "trading service not supported")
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
    match websocket {
        Ok(websocket) => websocket
            .on_upgrade(move |socket| ws::handle_ws(state.actor, socket, query))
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
    if account.is_empty() || account == actor.settings().primary_account {
        return None;
    }
    Some((
        StatusCode::NOT_FOUND,
        Json(json!({"account": account, "error": "account not found"})),
    ))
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
