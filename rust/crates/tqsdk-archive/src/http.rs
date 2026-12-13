use std::collections::HashMap;
use std::sync::Arc;

use axum::extract::{Query, State};
use axum::http::{HeaderMap, StatusCode};
use axum::response::{IntoResponse, Response};
use axum::routing::get;
use axum::{Json, Router};
use serde_json::{Value, json};
use tower_http::trace::TraceLayer;

use crate::db::ArchiveDb;
use crate::{ArchiveFile, period_duration};

#[derive(Clone)]
pub struct AppState {
    pub db: ArchiveDb,
    pub config: ArchiveFile,
}

pub fn router(db: ArchiveDb, config: ArchiveFile) -> Router {
    let state = Arc::new(AppState { db, config });
    Router::new()
        .route("/healthz", get(health))
        .route("/v1/status", get(status))
        .route("/v1/klines", get(klines))
        .route("/v1/coverage", get(coverage))
        .route("/v1/ticks", get(ticks))
        .fallback(not_found)
        .with_state(state)
        .layer(TraceLayer::new_for_http())
}

async fn health() -> Json<Value> {
    Json(json!({"ok": true, "service": "tqsdk-archived"}))
}

async fn status(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
) -> Result<Json<Value>, ApiError> {
    authorize(&state, &headers)?;
    let config = state.config.archive.clone();
    let db = state.db.clone();
    let value = task(move || {
        Ok(db.status(
            &config.memory_limit,
            &config.temp_directory.display().to_string(),
            &config.max_temp_directory_size,
        ))
    })
    .await?;
    Ok(Json(value))
}

async fn klines(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
    Query(query): Query<HashMap<String, String>>,
) -> Result<Json<Value>, ApiError> {
    authorize(&state, &headers)?;
    let symbol = query
        .get("symbol")
        .filter(|value| !value.is_empty())
        .ok_or_else(|| ApiError::bad("symbol and duration_ns are required"))?
        .clone();
    let duration_ns = query
        .get("duration_ns")
        .and_then(|value| value.parse::<i64>().ok())
        .filter(|value| *value > 0)
        .ok_or_else(|| ApiError::bad("invalid duration_ns"))?;
    let limit = query
        .get("limit")
        .map(|value| {
            value
                .parse::<usize>()
                .map_err(|_| ApiError::bad("invalid limit"))
        })
        .transpose()?
        .unwrap_or(state.config.archive.page_limit)
        .clamp(1, 5000);
    let db = state.db.clone();
    if let Some(before_ns) = query.get("before_ns") {
        let before_ns = before_ns
            .parse::<i64>()
            .ok()
            .filter(|value| *value > 0)
            .ok_or_else(|| ApiError::bad("invalid before_ns"))?;
        let query_symbol = symbol.clone();
        let (bars, has_more) =
            task(move || db.page_before(&query_symbol, duration_ns, before_ns, limit)).await?;
        let mut out = json!({
            "symbol": symbol,
            "duration_ns": duration_ns,
            "bars": bars,
            "has_more": has_more,
            "source": "archive",
            "limit": limit,
        });
        if let Some(first) = out["bars"].as_array().and_then(|bars| bars.first())
            && let Some(next) = first.get("datetime")
        {
            out["next_before"] = next.clone();
        }
        return Ok(Json(out));
    }
    let start_ns = query
        .get("start_ns")
        .and_then(|value| value.parse::<i64>().ok())
        .unwrap_or(0);
    let end_ns = query
        .get("end_ns")
        .and_then(|value| value.parse::<i64>().ok())
        .unwrap_or(0);
    let query_symbol = symbol.clone();
    let bars =
        task(move || db.page_range(&query_symbol, duration_ns, start_ns, end_ns, limit)).await?;
    Ok(Json(json!({
        "symbol": symbol,
        "duration_ns": duration_ns,
        "bars": bars,
        "has_more": false,
        "source": "archive",
        "limit": limit,
    })))
}

async fn coverage(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
    Query(query): Query<HashMap<String, String>>,
) -> Result<Json<Value>, ApiError> {
    authorize(&state, &headers)?;
    let symbol = query
        .get("symbol")
        .filter(|value| !value.is_empty())
        .ok_or_else(|| ApiError::bad("symbol and duration_ns are required"))?
        .clone();
    let duration_ns = query
        .get("duration_ns")
        .and_then(|value| value.parse::<i64>().ok())
        .filter(|value| *value > 0)
        .ok_or_else(|| ApiError::bad("invalid duration_ns"))?;
    let db = state.db.clone();
    Ok(Json(task(move || db.coverage(&symbol, duration_ns)).await?))
}

async fn ticks(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
    Query(query): Query<HashMap<String, String>>,
) -> Result<Json<Value>, ApiError> {
    authorize(&state, &headers)?;
    if state.config.archive.ticks_dir.as_os_str().is_empty() {
        return Err(ApiError::new(
            StatusCode::NOT_IMPLEMENTED,
            "ticks_dir is not configured",
        ));
    }
    let symbol = query
        .get("symbol")
        .filter(|value| !value.is_empty())
        .ok_or_else(|| ApiError::bad("symbol is required"))?
        .clone();
    let limit = query
        .get("limit")
        .map(|value| {
            value
                .parse::<usize>()
                .map_err(|_| ApiError::bad("invalid limit"))
        })
        .transpose()?
        .unwrap_or(100)
        .clamp(1, 10_000);
    let db = state.db.clone();
    let ticks_dir = state.config.archive.ticks_dir.clone();
    let query_symbol = symbol.clone();
    let ticks = task(move || db.read_ticks(&ticks_dir, &query_symbol, limit)).await?;
    Ok(Json(
        json!({"symbol": symbol, "ticks": ticks, "limit": limit}),
    ))
}

async fn not_found() -> Response {
    (StatusCode::NOT_FOUND, Json(json!({"error": "not found"}))).into_response()
}

fn authorize(state: &AppState, headers: &HeaderMap) -> Result<(), ApiError> {
    let token = if state.config.archive.http.token.is_empty() {
        &state.config.archive.token
    } else {
        &state.config.archive.http.token
    };
    if token.is_empty() {
        return Ok(());
    }
    let value = headers
        .get(axum::http::header::AUTHORIZATION)
        .and_then(|value| value.to_str().ok())
        .unwrap_or_default();
    if value == token || value == format!("Bearer {token}") {
        Ok(())
    } else {
        Err(ApiError::new(StatusCode::UNAUTHORIZED, "unauthorized"))
    }
}

async fn task<T, F>(work: F) -> Result<T, ApiError>
where
    T: Send + 'static,
    F: FnOnce() -> Result<T, String> + Send + 'static,
{
    tokio::task::spawn_blocking(work)
        .await
        .map_err(|error| ApiError::internal(error.to_string()))?
        .map_err(ApiError::internal)
}

pub struct ApiError {
    status: StatusCode,
    message: String,
}

impl ApiError {
    fn new(status: StatusCode, message: impl Into<String>) -> Self {
        Self {
            status,
            message: message.into(),
        }
    }
    fn bad(message: impl Into<String>) -> Self {
        Self::new(StatusCode::BAD_REQUEST, message)
    }
    fn internal(message: impl Into<String>) -> Self {
        Self::new(StatusCode::INTERNAL_SERVER_ERROR, message)
    }
}

impl IntoResponse for ApiError {
    fn into_response(self) -> Response {
        (self.status, Json(json!({"error": self.message}))).into_response()
    }
}

#[allow(dead_code)]
fn validate_period(period: &str) -> bool {
    period_duration(period) > 0
}
