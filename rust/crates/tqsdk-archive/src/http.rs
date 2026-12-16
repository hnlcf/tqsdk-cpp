use std::collections::{BTreeSet, HashMap};
use std::net::SocketAddr;
use std::path::PathBuf;
use std::sync::Arc;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use axum::body::Body;
use axum::extract::{DefaultBodyLimit, Path, Query, State};
use axum::http::{HeaderMap, StatusCode, header};
use axum::response::{IntoResponse, Response};
use axum::routing::{get, post};
use axum::{Json, Router};
use serde_json::{Value, json};
use tokio::net::{TcpListener, TcpStream};
use tokio::task::JoinSet;
use tokio_rustls::TlsAcceptor;
use tower_http::trace::TraceLayer;
use tqsdk_ipc::TlsOptions;

use crate::db::ArchiveDb;
use crate::history::{HistoryClient, HistoryOptions};
use crate::jobs::{JobState, JobStore};
use crate::tick_service::TickService;
use crate::{ArchiveFile, HttpTlsSection, period_duration};

#[derive(Clone)]
pub struct AppState {
    pub db: ArchiveDb,
    pub config: ArchiveFile,
    pub jobs: JobStore,
    pub tick_service: TickService,
}

pub fn tls_options(section: &HttpTlsSection) -> Result<TlsOptions, String> {
    Ok(TlsOptions {
        ca_file: std::path::PathBuf::from(&section.ca_file),
        cert_file: std::path::PathBuf::from(&section.cert_file),
        key_file: std::path::PathBuf::from(&section.key_file),
        server_name: if section.server_name.is_empty() {
            "localhost".to_string()
        } else {
            section.server_name.clone()
        },
        verify_peer: section.verify_peer,
        require_client_cert: section.require_client_cert,
    })
}

/// Axum listener that accepts TCP connections and performs a server-side TLS
/// handshake before handing the stream to the HTTP server.
pub struct TlsListener {
    listener: TcpListener,
    acceptor: TlsAcceptor,
    local: SocketAddr,
}

impl TlsListener {
    pub fn new(listener: TcpListener, acceptor: TlsAcceptor, local: SocketAddr) -> Self {
        Self {
            listener,
            acceptor,
            local,
        }
    }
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
                        tracing::warn!(%error, "archive TLS handshake failed");
                        continue;
                    }
                },
                Err(error) => {
                    tracing::warn!(%error, "archive TCP accept failed");
                    tokio::time::sleep(Duration::from_millis(50)).await;
                }
            }
        }
    }

    fn local_addr(&self) -> std::io::Result<Self::Addr> {
        Ok(self.local)
    }
}

pub fn router(db: ArchiveDb, config: ArchiveFile) -> Router {
    router_with_service(db, config).0
}

pub fn router_with_service(db: ArchiveDb, config: ArchiveFile) -> (Router, TickService) {
    let jobs = JobStore::with_path(config.archive.jobs_file.clone());
    let tick_service = TickService::default();
    let state = Arc::new(AppState {
        db,
        config: config.clone(),
        jobs,
        tick_service: tick_service.clone(),
    });
    if config.archive.tick.enabled && !config.archive.ticks_dir.as_os_str().is_empty() {
        let tick_db = state.db.clone();
        let tick_config = config.clone();
        if let Err(error) = state.tick_service.start(tick_config, tick_db) {
            tracing::warn!(%error, "tick collector auto-start failed");
        }
    }
    let router = Router::new()
        .route("/healthz", get(health))
        .route("/metrics", get(metrics))
        .route("/v1/status", get(status))
        .route("/v1/backup", post(backup))
        .route("/v1/klines", get(klines))
        .route("/v1/coverage", get(coverage))
        .route("/v1/ticks", get(ticks))
        .route("/v1/ticks/ingest", post(ingest_ticks))
        .route("/v1/jobs", get(jobs_list).post(jobs_submit))
        .route("/v1/jobs/{id}", get(job_get))
        .route("/v1/jobs/{id}/cancel", post(job_cancel))
        .route("/v1/services/tick", get(tick_status))
        .route("/v1/services/tick/start", post(tick_start))
        .route("/v1/services/tick/stop", post(tick_stop))
        .fallback(not_found)
        .with_state(state)
        .layer(DefaultBodyLimit::max(8 * 1024 * 1024))
        .layer(TraceLayer::new_for_http());
    (router, tick_service)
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

async fn metrics(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
) -> Result<Response, ApiError> {
    authorize(&state, &headers)?;
    let config = state.config.archive.clone();
    let db = state.db.clone();
    let status = task(move || {
        Ok(db.status(
            &config.memory_limit,
            &config.temp_directory.display().to_string(),
            &config.max_temp_directory_size,
        ))
    })
    .await?;
    let mut out = String::new();
    out.push_str("# HELP tqsdk_archive_up Archive HTTP daemon availability\n");
    out.push_str("# TYPE tqsdk_archive_up gauge\n");
    out.push_str("tqsdk_archive_up 1\n");
    out.push_str("# HELP tqsdk_archive_schema_version DuckDB schema version\n");
    out.push_str("# TYPE tqsdk_archive_schema_version gauge\n");
    let schema_version = status
        .get("schema_version")
        .and_then(|value| {
            value
                .as_u64()
                .or_else(|| value.as_str().and_then(|text| text.parse::<u64>().ok()))
        })
        .unwrap_or(0);
    out.push_str(&format!("tqsdk_archive_schema_version {schema_version}\n"));
    for (metric, help, field) in [
        (
            "tqsdk_archive_kline_rows",
            "Rows in kline_bars table",
            "kline_rows",
        ),
        (
            "tqsdk_archive_kline_series",
            "Distinct series in series_state table",
            "kline_series",
        ),
    ] {
        out.push_str(&format!("# HELP {metric} {help}\n# TYPE {metric} gauge\n"));
        out.push_str(&format!(
            "{metric} {}\n",
            status.get(field).and_then(Value::as_u64).unwrap_or(0)
        ));
    }
    out.push_str("# HELP tqsdk_archive_tick_enabled Tick collector configured\n");
    out.push_str("# HELP tqsdk_archive_tick_running Tick collector running\n");
    out.push_str("# HELP tqsdk_archive_tick_symbols Tick collector symbol count\n");
    out.push_str("# TYPE tqsdk_archive_tick_enabled gauge\n");
    out.push_str("# TYPE tqsdk_archive_tick_running gauge\n");
    out.push_str("# TYPE tqsdk_archive_tick_symbols gauge\n");
    out.push_str(&format!(
        "tqsdk_archive_tick_enabled {}\n",
        u8::from(state.config.archive.tick.enabled)
    ));
    out.push_str(&format!(
        "tqsdk_archive_tick_running {}\n",
        u8::from(state.tick_service.running())
    ));
    out.push_str(&format!(
        "tqsdk_archive_tick_symbols {}\n",
        state.tick_service.symbols()
    ));
    let job_list = state.jobs.list();
    let states = [
        "queued",
        "running",
        "cancelled",
        "done",
        "failed",
        "interrupted",
    ];
    out.push_str("# HELP tqsdk_archive_jobs Jobs by state\n");
    out.push_str("# TYPE tqsdk_archive_jobs gauge\n");
    for state_name in states {
        let count = job_list
            .iter()
            .filter(|job| job.get("state").and_then(Value::as_str) == Some(state_name))
            .count();
        out.push_str(&format!(
            "tqsdk_archive_jobs{{state=\"{state_name}\"}} {count}\n"
        ));
    }
    Response::builder()
        .status(StatusCode::OK)
        .header(
            header::CONTENT_TYPE,
            "text/plain; version=0.0.4; charset=utf-8",
        )
        .body(Body::from(out))
        .map_err(|error| ApiError::internal(error.to_string()))
}

async fn backup(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
    Query(query): Query<HashMap<String, String>>,
) -> Result<Json<Value>, ApiError> {
    authorize(&state, &headers)?;
    let keep = match query.get("keep") {
        Some(raw) if !raw.trim().is_empty() => raw
            .trim()
            .parse::<usize>()
            .map_err(|_| ApiError::bad("invalid keep"))?,
        _ => state.config.archive.backup_keep,
    };
    let base = if state.config.archive.backup_dir.as_os_str().is_empty() {
        PathBuf::from("archive/backups")
    } else {
        state.config.archive.backup_dir.clone()
    };
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_millis())
        .unwrap_or(0);
    let destination = base.join(format!("backup_{stamp}"));
    let db = state.db.clone();
    let target = destination.clone();
    task(move || db.export_database(&target)).await?;
    let (files, bytes) = summarize_directory(&destination).map_err(ApiError::internal)?;
    let pruned = prune_backups(&base, keep, &destination).map_err(ApiError::internal)?;
    Ok(Json(json!({
        "ok": true,
        "path": destination.display().to_string(),
        "files": files,
        "bytes": bytes,
        "format": "duckdb_export_parquet",
        "pruned": pruned,
    })))
}

fn prune_backups(
    base: &std::path::Path,
    keep: usize,
    current: &std::path::Path,
) -> Result<usize, String> {
    if keep == 0 {
        return Ok(0);
    }
    let entries = match std::fs::read_dir(base) {
        Ok(entries) => entries,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(0),
        Err(error) => return Err(format!("read backup dir {}: {error}", base.display())),
    };
    let mut backups: Vec<(String, PathBuf, std::time::SystemTime)> = Vec::new();
    for entry in entries {
        let entry = entry.map_err(|error| error.to_string())?;
        let name = entry.file_name().to_string_lossy().to_string();
        if !name.starts_with("backup_") {
            continue;
        }
        let file_type = entry.file_type().map_err(|error| error.to_string())?;
        if file_type.is_dir() {
            let modified = entry
                .metadata()
                .ok()
                .and_then(|metadata| metadata.modified().ok())
                .unwrap_or(std::time::UNIX_EPOCH);
            backups.push((name, entry.path(), modified));
        }
    }
    backups.sort_by(|left, right| {
        let left_current = left.1 == current;
        let right_current = right.1 == current;
        if left_current != right_current {
            return if left_current {
                std::cmp::Ordering::Less
            } else {
                std::cmp::Ordering::Greater
            };
        }
        right.2.cmp(&left.2).then_with(|| right.0.cmp(&left.0))
    });
    let mut pruned = 0usize;
    for (index, (_, path, _)) in backups.into_iter().enumerate() {
        if index >= keep && path != current {
            std::fs::remove_dir_all(&path)
                .map_err(|error| format!("remove old backup {}: {error}", path.display()))?;
            pruned += 1;
        }
    }
    Ok(pruned)
}

fn summarize_directory(root: &std::path::Path) -> Result<(usize, u64), String> {
    fn visit(path: &std::path::Path, files: &mut usize, bytes: &mut u64) -> Result<(), String> {
        let entries = std::fs::read_dir(path)
            .map_err(|error| format!("read backup dir {}: {error}", path.display()))?;
        for entry in entries {
            let entry = entry.map_err(|error| error.to_string())?;
            let metadata = entry.metadata().map_err(|error| error.to_string())?;
            if metadata.is_dir() {
                visit(&entry.path(), files, bytes)?;
            } else if metadata.is_file() {
                *files += 1;
                *bytes += metadata.len();
            }
        }
        Ok(())
    }
    let mut files = 0usize;
    let mut bytes = 0u64;
    visit(root, &mut files, &mut bytes)?;
    Ok((files, bytes))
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

async fn ingest_ticks(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
    Json(body): Json<Value>,
) -> Result<Json<Value>, ApiError> {
    authorize(&state, &headers)?;
    if state.config.archive.ticks_dir.as_os_str().is_empty() {
        return Err(ApiError::new(
            StatusCode::NOT_IMPLEMENTED,
            "ticks_dir is not configured",
        ));
    }
    let ticks = body
        .get("ticks")
        .and_then(Value::as_array)
        .cloned()
        .ok_or_else(|| ApiError::bad("ticks array is required"))?;
    let db = state.db.clone();
    let ticks_dir = state.config.archive.ticks_dir.clone();
    let (accepted, files) = task(move || db.write_ticks_json(&ticks_dir, &ticks)).await?;
    Ok(Json(
        json!({"ok": true, "accepted": accepted, "files": files}),
    ))
}

async fn tick_status(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
) -> Result<Json<Value>, ApiError> {
    authorize(&state, &headers)?;
    Ok(Json(json!({
        "enabled": state.config.archive.tick.enabled,
        "running": state.tick_service.running(),
        "symbols": state.tick_service.symbols(),
    })))
}

async fn tick_start(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
) -> Result<Json<Value>, ApiError> {
    authorize(&state, &headers)?;
    state
        .tick_service
        .start(state.config.clone(), state.db.clone())
        .map_err(ApiError::internal)?;
    Ok(Json(json!({"ok": true, "running": true})))
}

async fn tick_stop(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
) -> Result<Json<Value>, ApiError> {
    authorize(&state, &headers)?;
    state.tick_service.stop().await;
    Ok(Json(json!({"ok": true, "running": false})))
}

async fn jobs_list(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
) -> Result<Json<Value>, ApiError> {
    authorize(&state, &headers)?;
    Ok(Json(json!({"jobs": state.jobs.list()})))
}

async fn job_get(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
    Path(id): Path<String>,
) -> Result<Json<Value>, ApiError> {
    authorize(&state, &headers)?;
    state
        .jobs
        .get(&id)
        .map(Json)
        .ok_or_else(|| ApiError::new(StatusCode::NOT_FOUND, "job not found"))
}

async fn job_cancel(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
    Path(id): Path<String>,
) -> Result<Json<Value>, ApiError> {
    authorize(&state, &headers)?;
    state
        .jobs
        .get(&id)
        .ok_or_else(|| ApiError::new(StatusCode::NOT_FOUND, "job not found"))?;
    state.jobs.cancel(&id);
    let updated = state
        .jobs
        .get(&id)
        .ok_or_else(|| ApiError::new(StatusCode::NOT_FOUND, "job not found"))?;
    Ok(Json(updated))
}

async fn jobs_submit(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
    Json(body): Json<Value>,
) -> Result<Json<Value>, ApiError> {
    authorize(&state, &headers)?;
    let kind = body
        .get("kind")
        .and_then(Value::as_str)
        .filter(|kind| !kind.is_empty())
        .ok_or_else(|| ApiError::bad("kind is required"))?
        .to_string();
    let mut params = body.get("params").cloned().unwrap_or_else(|| json!({}));
    if matches!(kind.as_str(), "backfill" | "update")
        && params
            .get("symbol")
            .and_then(Value::as_array)
            .is_none_or(|symbols| symbols.is_empty())
        && (params.get("all").and_then(Value::as_bool).unwrap_or(false)
            || params
                .get("priority")
                .and_then(Value::as_bool)
                .unwrap_or(false))
    {
        let mut symbols = crate::resolve_universe(&state.config.archive).map_err(ApiError::bad)?;
        let limit = params
            .get("max_symbols")
            .and_then(Value::as_u64)
            .unwrap_or(0) as usize;
        if limit > 0 {
            symbols.truncate(limit);
        }
        if symbols.is_empty() {
            return Err(ApiError::bad("archive universe resolved no symbols"));
        }
        params["symbol"] = json!(symbols);
    }
    let job = state.jobs.create(&kind, params.clone());
    let id = job["id"].as_str().unwrap_or_default().to_string();
    tracing::info!(
        job_id = %id,
        kind = %kind,
        symbols = params.get("symbol").and_then(|value| value.as_array()).map_or(0, Vec::len),
        "archive job queued"
    );
    let jobs = state.jobs.clone();
    let db = state.db.clone();
    let ticks_dir = state.config.archive.ticks_dir.clone();
    let tq = state.config.archive.tq.clone();
    if matches!(kind.as_str(), "backfill" | "update") {
        let jobs = jobs.clone();
        let db = db.clone();
        let kind = kind.clone();
        tokio::spawn(async move {
            let proxies = proxy_list(&tq.backfill_proxies, &tq.proxy);
            let options = HistoryOptions {
                host: tq.host,
                port: tq.port.parse().unwrap_or(443),
                path: tq.path,
                proxies,
            };
            match run_history_job(&db, &options, &kind, &params, &jobs, &id).await {
                Ok(_message) if jobs.is_cancelled(&id) => {
                    jobs.update(&id, JobState::Cancelled, "cancelled");
                }
                Ok(message) => {
                    jobs.update(&id, JobState::Done, &message);
                }
                Err(_) if jobs.is_cancelled(&id) => {
                    jobs.update(&id, JobState::Cancelled, "cancelled");
                }
                Err(error) => {
                    jobs.update(&id, JobState::Failed, &error);
                }
            }
        });
    } else {
        tokio::task::spawn_blocking(move || {
            tracing::debug!(job_id = %id, kind = %kind, "archive blocking job started");
            let result = match kind.as_str() {
                "import" => import_job(&db, &params),
                "compact_ticks" => db.compact_ticks(&ticks_dir).map(|(partitions, files)| {
                    format!("compacted {partitions} partitions, removed {files} files")
                }),
                "derive" => derive_job(&db, &params, &ticks_dir),
                other => Err(format!(
                    "job kind '{other}' is not implemented by native archive"
                )),
            };
            match result {
                Ok(message) => {
                    tracing::info!(job_id = %id, kind = %kind, %message, "archive job done");
                    jobs.update(&id, JobState::Done, &message);
                }
                Err(error) => {
                    tracing::warn!(job_id = %id, kind = %kind, %error, "archive job failed");
                    jobs.update(&id, JobState::Failed, &error);
                }
            }
        });
    }
    Ok(Json(job))
}

fn proxy_list(backfill: &str, fallback: &str) -> Vec<String> {
    let mut proxies: Vec<String> = backfill
        .split(',')
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .map(str::to_string)
        .collect();
    if proxies.is_empty() && !fallback.trim().is_empty() {
        proxies.push(fallback.trim().to_string());
    }
    proxies
}

static PROXY_CURSOR: AtomicUsize = AtomicUsize::new(0);

const MAX_HISTORY_PAGE_ATTEMPTS: u32 = 40;

fn is_transient_history_error(error: &str) -> bool {
    let lower = error.to_ascii_lowercase();
    !(lower.contains("invalid kline history")
        || lower.contains("decode")
        || lower.contains("unknown period")
        || lower.contains("not supported"))
}

async fn fetch_history_page(
    options: &HistoryOptions,
    client: &mut HistoryClient,
    jobs: &JobStore,
    job_id: &str,
    symbol: &str,
    duration_ns: i64,
    before_ns: i64,
) -> Result<Option<Vec<Value>>, String> {
    let mut attempt = 0u32;
    loop {
        if jobs.is_cancelled(job_id) {
            return Ok(None);
        }
        let proxy = if options.proxies.is_empty() {
            None
        } else {
            let index = PROXY_CURSOR.fetch_add(1, Ordering::Relaxed) % options.proxies.len();
            Some(options.proxies[index].as_str())
        };
        match client
            .fetch_page(proxy, symbol, duration_ns, before_ns, 2000)
            .await
        {
            Ok(bars) => return Ok(Some(bars)),
            Err(error) => {
                if !is_transient_history_error(&error) {
                    return Err(error);
                }
                attempt = attempt.saturating_add(1);
                if attempt >= MAX_HISTORY_PAGE_ATTEMPTS {
                    return Err(format!(
                        "history page failed after {attempt} attempts: {error}"
                    ));
                }
                let delay = Duration::from_secs(u64::from(attempt.saturating_mul(2)).min(30));
                tracing::warn!(
                    job_id = %job_id,
                    %symbol,
                    duration_ns,
                    attempt,
                    proxy = proxy.unwrap_or("direct"),
                    %error,
                    retry_in_secs = delay.as_secs(),
                    "archive history page failed; retrying"
                );
                if !jobs.sleep_cancellable(job_id, delay).await {
                    return Ok(None);
                }
            }
        }
    }
}

async fn run_history_job(
    db: &ArchiveDb,
    options: &HistoryOptions,
    kind: &str,
    params: &Value,
    jobs: &JobStore,
    job_id: &str,
) -> Result<String, String> {
    let symbols: Vec<String> = match params.get("symbol") {
        Some(Value::String(symbol)) => vec![symbol.clone()],
        Some(Value::Array(values)) => values
            .iter()
            .filter_map(Value::as_str)
            .map(str::to_string)
            .collect(),
        _ => Vec::new(),
    };
    if symbols.is_empty() {
        return Err("backfill/update requires params.symbol".to_string());
    }

    // A backfill without an explicit period covers every native period.
    // Derived periods are produced by the separate `derive` job.
    let periods: Vec<String> = match params.get("period").and_then(Value::as_str) {
        Some(period) => vec![period.to_string()],
        None => match params.get("periods") {
            Some(Value::Array(values)) => values
                .iter()
                .filter_map(Value::as_str)
                .map(str::to_string)
                .collect(),
            _ => crate::PERIODS
                .iter()
                .filter(|(_, _, native)| *native)
                .map(|(period, _, _)| (*period).to_string())
                .collect(),
        },
    };
    let skip_periods: BTreeSet<String> = params
        .get("skip_periods")
        .and_then(Value::as_array)
        .map(|values| {
            values
                .iter()
                .filter_map(Value::as_str)
                .map(str::to_string)
                .collect()
        })
        .unwrap_or_default();
    let periods: Vec<String> = periods
        .into_iter()
        .filter(|period| !skip_periods.contains(period))
        .collect();
    if periods.is_empty() {
        return Err("backfill/update has no periods".to_string());
    }
    let mut durations = Vec::with_capacity(periods.len());
    for period in &periods {
        let duration = crate::period_duration(period);
        if duration == 0 {
            return Err(format!("unknown period {period}"));
        }
        durations.push((period.clone(), duration));
    }
    // Fetch short periods first so progress is visible early and an interrupted
    // backfill resumes the deepest (minute) history last.
    durations.sort_by_key(|(_, duration)| std::cmp::Reverse(*duration));

    let configured_max_pages = params
        .get("max_pages")
        .and_then(Value::as_u64)
        .unwrap_or(200);
    let max_pages = if kind == "update" {
        1
    } else if configured_max_pages == 0 {
        usize::MAX
    } else {
        configured_max_pages as usize
    };

    let workers = params
        .get("workers")
        .and_then(Value::as_u64)
        .unwrap_or(8)
        .clamp(1, 32) as usize;
    let mut work = Vec::with_capacity(symbols.len() * durations.len());
    for (period, duration) in &durations {
        for symbol in &symbols {
            work.push((symbol.clone(), period.clone(), *duration));
        }
    }
    let resume = params
        .get("resume")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let refresh = params
        .get("refresh")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let resume_series = resume && !refresh;
    let mut skipped = 0usize;
    if resume_series {
        let resume_db = db.clone();
        let completed: BTreeSet<(String, i64)> =
            tokio::task::spawn_blocking(move || resume_db.completed_series())
                .await
                .map_err(|error| format!("archive resume query task: {error}"))??;
        let before = work.len();
        work.retain(|(symbol, _, duration)| !completed.contains(&(symbol.clone(), *duration)));
        skipped = before.saturating_sub(work.len());
    }
    if work.is_empty() {
        jobs.progress(job_id, 0, 0, 0, "");
        return Ok(format!(
            "{kind} has no pending series (resume skipped {skipped})"
        ));
    }
    tracing::info!(
        job_id = %job_id,
        workers,
        series = work.len(),
        skipped,
        "archive backfill workers starting"
    );
    jobs.update(job_id, JobState::Running, "archive job running");

    let mut tasks: JoinSet<Result<usize, String>> = JoinSet::new();
    let mut next = 0usize;
    let mut completed_count = 0usize;
    let mut total = 0usize;
    while next < work.len() && tasks.len() < workers {
        let current = format!("{}:{}", work[next].0, work[next].1);
        jobs.progress(job_id, completed_count, work.len(), total, &current);
        spawn_series(
            &mut tasks,
            db,
            options,
            jobs,
            job_id,
            &work[next],
            max_pages,
            kind,
            resume_series,
        );
        next += 1;
    }
    while let Some(result) = tasks.join_next().await {
        match result {
            Ok(Ok(count)) => {
                total += count;
                completed_count += 1;
                jobs.progress(job_id, completed_count, work.len(), total, "");
            }
            Ok(Err(error)) => {
                tasks.abort_all();
                return Err(error);
            }
            Err(error) => {
                tasks.abort_all();
                return Err(format!("archive worker join: {error}"));
            }
        }
        if jobs.is_cancelled(job_id) {
            tasks.abort_all();
            return Ok("cancelled".to_string());
        }
        if next < work.len() {
            let current = format!("{}:{}", work[next].0, work[next].1);
            jobs.progress(job_id, completed_count, work.len(), total, &current);
            spawn_series(
                &mut tasks,
                db,
                options,
                jobs,
                job_id,
                &work[next],
                max_pages,
                kind,
                resume_series,
            );
            next += 1;
        }
    }
    Ok(format!(
        "{kind} {total} bars for {} symbols x {} periods ({workers} workers)",
        symbols.len(),
        durations.len()
    ))
}

#[allow(clippy::too_many_arguments)]
fn spawn_series(
    tasks: &mut JoinSet<Result<usize, String>>,
    db: &ArchiveDb,
    options: &HistoryOptions,
    jobs: &JobStore,
    job_id: &str,
    work: &(String, String, i64),
    max_pages: usize,
    kind: &str,
    resume: bool,
) {
    tasks.spawn(run_series(
        db.clone(),
        options.clone(),
        jobs.clone(),
        job_id.to_string(),
        work.0.clone(),
        work.1.clone(),
        work.2,
        max_pages,
        kind.to_string(),
        resume,
    ));
}

async fn flush_rows(db: &ArchiveDb, kind: &str, rows: &mut Vec<Value>) -> Result<usize, String> {
    if rows.is_empty() {
        return Ok(0);
    }
    let batch = std::mem::take(rows);
    let db = db.clone();
    let kind = kind.to_string();
    tokio::task::spawn_blocking(move || db.bars_upsert_json(&batch, &kind))
        .await
        .map_err(|error| format!("archive db write task: {error}"))?
}

#[allow(clippy::too_many_arguments)]
async fn run_series(
    db: ArchiveDb,
    options: HistoryOptions,
    jobs: JobStore,
    job_id: String,
    symbol: String,
    period: String,
    duration: i64,
    max_pages: usize,
    kind: String,
    resume: bool,
) -> Result<usize, String> {
    tracing::info!(
        job_id = %job_id,
        %symbol,
        %period,
        "archive backfill symbol started"
    );
    let lookup_db = db.clone();
    let lookup_symbol = symbol.clone();
    let existing =
        tokio::task::spawn_blocking(move || lookup_db.series_state(&lookup_symbol, duration))
            .await
            .map_err(|error| format!("archive series state task: {error}"))??;
    let resume_before = if resume {
        existing
            .as_ref()
            .filter(|state| !state.history_complete && state.earliest_ns > 0)
            .map(|state| state.earliest_ns)
    } else {
        None
    };
    let mut before = resume_before.unwrap_or_else(|| now_ns() + duration);
    let mut pages = 0usize;
    let mut total = 0usize;
    let existing_complete = existing
        .as_ref()
        .is_some_and(|state| state.history_complete);
    // A backfill is only complete once it reaches the upstream boundary in
    // this run. Reusing a stale history_complete flag would mark a refresh or
    // max_pages-truncated fetch as complete.
    let mut complete = kind == "update" && existing_complete;
    // Incremental updates only need to refresh the previous latest bar and
    // append bars after it; older bars in the latest page are already stored.
    let update_floor = if kind == "update" {
        existing.as_ref().map(|state| state.latest_ns).unwrap_or(0)
    } else {
        0
    };
    let mut cancelled = false;
    let mut pending_rows: Vec<Value> = Vec::with_capacity(50_000);
    let mut client = HistoryClient::new(options.clone());
    loop {
        if jobs.is_cancelled(&job_id) {
            cancelled = true;
            break;
        }
        let Some(bars) = fetch_history_page(
            &options,
            &mut client,
            &jobs,
            &job_id,
            &symbol,
            duration,
            before,
        )
        .await?
        else {
            cancelled = true;
            break;
        };
        if bars.is_empty() {
            if kind != "update" {
                complete = true;
            }
            break;
        }
        let first = bars
            .first()
            .and_then(|bar| bar.get("datetime"))
            .and_then(Value::as_i64)
            .unwrap_or(0);
        pending_rows.extend(
            bars.iter()
                .filter(|bar| {
                    update_floor <= 0
                        || bar.get("datetime").and_then(Value::as_i64).unwrap_or(0) >= update_floor
                })
                .map(|bar| json!({"symbol": symbol, "duration_ns": duration, "bar": bar})),
        );
        if pending_rows.len() >= 50_000 {
            total += flush_rows(&db, &kind, &mut pending_rows).await?;
        }
        pages += 1;
        if first > 0 {
            before = first;
        } else {
            if kind != "update" {
                complete = true;
            }
            break;
        }
        if bars.len() < 2000 {
            if kind != "update" {
                complete = true;
            }
            break;
        }
        if pages >= max_pages {
            break;
        }
    }
    total += flush_rows(&db, &kind, &mut pending_rows).await?;
    let old_earliest = existing
        .as_ref()
        .map(|state| state.earliest_ns)
        .unwrap_or(0);
    let old_latest = existing.as_ref().map(|state| state.latest_ns).unwrap_or(0);
    let old_complete_before = existing
        .as_ref()
        .map(|state| state.complete_before_ns)
        .unwrap_or(0);
    let state_db = db.clone();
    let state_symbol = symbol.clone();
    tokio::task::spawn_blocking(move || {
        let (db_earliest, db_latest) = state_db.bar_bounds(&state_symbol, duration)?;
        let earliest = match (old_earliest, db_earliest) {
            (existing, 0) => existing,
            (0, fetched) => fetched,
            (existing, fetched) => existing.min(fetched),
        };
        let latest = old_latest.max(db_latest);
        let complete_before_ns = if complete {
            earliest
        } else {
            old_complete_before
        };
        state_db.upsert_series_state(&crate::db::SeriesState {
            symbol: &state_symbol,
            duration_ns: duration,
            earliest_ns: earliest,
            latest_ns: latest,
            complete_before_ns,
            history_complete: complete,
            status: if cancelled { "cancelled" } else { "ok" },
            last_error: "",
        })
    })
    .await
    .map_err(|error| format!("archive db state task: {error}"))??;
    tracing::debug!(
        job_id = %job_id,
        %symbol,
        %period,
        pages,
        total,
        complete,
        cancelled,
        "archive backfill symbol finished"
    );
    Ok(total)
}

fn import_job(db: &ArchiveDb, params: &Value) -> Result<String, String> {
    let symbol = params
        .get("symbol")
        .and_then(Value::as_str)
        .ok_or_else(|| "symbol is required".to_string())?;
    let period = params
        .get("period")
        .and_then(Value::as_str)
        .ok_or_else(|| "period is required".to_string())?;
    let duration = crate::period_duration(period);
    if duration == 0 {
        return Err(format!("unknown period {period}"));
    }
    let file = params
        .get("file")
        .and_then(Value::as_str)
        .ok_or_else(|| "file is required".to_string())?;
    let text = std::fs::read_to_string(file).map_err(|error| error.to_string())?;
    let parsed: Value = serde_json::from_str(&text).map_err(|error| error.to_string())?;
    let bars = parsed
        .get("bars")
        .and_then(Value::as_array)
        .or_else(|| parsed.as_array())
        .cloned()
        .ok_or_else(|| "import file must be an array or {bars:[...]}".to_string())?;
    let rows: Vec<Value> = bars
        .into_iter()
        .map(|bar| json!({"symbol": symbol, "duration_ns": duration, "bar": bar}))
        .collect();
    let source = params
        .get("source")
        .and_then(Value::as_str)
        .unwrap_or("imported");
    let count = db.bars_upsert_json(&rows, source)?;
    Ok(format!("imported {count} bars"))
}

fn derive_job(
    db: &ArchiveDb,
    params: &Value,
    _ticks_dir: &std::path::Path,
) -> Result<String, String> {
    let symbols: Vec<String> = params
        .get("symbol")
        .and_then(Value::as_array)
        .map(|values| {
            values
                .iter()
                .filter_map(Value::as_str)
                .map(str::to_string)
                .collect()
        })
        .unwrap_or_default();
    if symbols.is_empty() {
        return Err("derive requires params.symbol".to_string());
    }
    let period = params
        .get("period")
        .and_then(Value::as_str)
        .ok_or_else(|| "derive requires params.period".to_string())?;
    let target = crate::period_duration(period);
    let source = match target {
        600_000_000_000 => 300_000_000_000,
        2_592_000_000_000_000 => 86_400_000_000_000,
        7_776_000_000_000_000 | 31_104_000_000_000_000 => 2_592_000_000_000_000,
        _ => return Err("period is not derivable".to_string()),
    };
    let full = params
        .get("refresh")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let mut total = 0;
    for symbol in symbols {
        // Re-derive from the first source bar covered by the latest existing
        // target bucket. A fresh series (or explicit refresh) derives the full
        // source history; scheduled updates only touch the trailing buckets.
        let target_latest = if full {
            0
        } else {
            db.bar_bounds(&symbol, target)?.1
        };
        let bars = db.bars_from(&symbol, source, target_latest)?;
        if bars.is_empty() {
            continue;
        }
        let derived = crate::derive_bars(target, &bars);
        let rows: Vec<Value> = derived
            .into_iter()
            .map(|bar| json!({"symbol": symbol, "duration_ns": target, "bar": bar}))
            .collect();
        total += db.bars_upsert_json(&rows, "derived")?;
    }
    Ok(format!("derived {total} bars"))
}

async fn not_found() -> Response {
    (StatusCode::NOT_FOUND, Json(json!({"error": "not found"}))).into_response()
}

fn constant_time_eq(left: &[u8], right: &[u8]) -> bool {
    let mut diff = left.len() ^ right.len();
    for index in 0..left.len().max(right.len()) {
        let a = left.get(index).copied().unwrap_or(0);
        let b = right.get(index).copied().unwrap_or(0);
        diff |= (a ^ b) as usize;
    }
    diff == 0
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
    let supplied = headers
        .get(axum::http::header::AUTHORIZATION)
        .and_then(|value| value.to_str().ok())
        .unwrap_or_default();
    let token_bytes = token.as_bytes();
    let raw_match = constant_time_eq(supplied.as_bytes(), token_bytes);
    let bearer_match = supplied
        .strip_prefix("Bearer ")
        .is_some_and(|value| constant_time_eq(value.as_bytes(), token_bytes));
    if raw_match || bearer_match {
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

fn now_ns() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|duration| duration.as_nanos() as i64)
        .unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn proxy_list_prefers_backfill_entries() {
        assert_eq!(
            proxy_list(
                " http://127.0.0.1:10901, ,socks5://127.0.0.1:10902 ",
                "http://127.0.0.1:10810"
            ),
            vec![
                "http://127.0.0.1:10901".to_string(),
                "socks5://127.0.0.1:10902".to_string()
            ]
        );
    }

    #[test]
    fn proxy_list_falls_back_to_auto_endpoint() {
        assert_eq!(
            proxy_list("", "http://127.0.0.1:10810"),
            vec!["http://127.0.0.1:10810".to_string()]
        );
        assert!(proxy_list(" , ", "  ").is_empty());
    }
}
