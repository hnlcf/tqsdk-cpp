use std::collections::BTreeSet;
use std::io::{Read, Write};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use serde_json::{Value, json};

static CSV_SEQ: AtomicU64 = AtomicU64::new(0);

const SCHEMA_VERSION: &str = "3";
const SCHEMA: &str = r#"
CREATE TABLE IF NOT EXISTS kline_bars (
    symbol VARCHAR NOT NULL, duration_ns BIGINT NOT NULL, datetime_ns BIGINT NOT NULL,
    open DOUBLE NOT NULL, high DOUBLE NOT NULL, low DOUBLE NOT NULL, close DOUBLE NOT NULL,
    volume UBIGINT NOT NULL, open_oi UBIGINT NOT NULL, close_oi UBIGINT NOT NULL,
    source VARCHAR NOT NULL, updated_ns BIGINT NOT NULL
);
CREATE TABLE IF NOT EXISTS series_state (
    symbol VARCHAR NOT NULL, duration_ns BIGINT NOT NULL, earliest_ns BIGINT NOT NULL,
    latest_ns BIGINT NOT NULL, complete_before_ns BIGINT NOT NULL,
    history_complete BOOLEAN NOT NULL DEFAULT FALSE, last_probe_ns BIGINT NOT NULL DEFAULT 0,
    status VARCHAR NOT NULL, last_error VARCHAR NOT NULL, last_run_ns BIGINT NOT NULL
);
CREATE TABLE IF NOT EXISTS sync_runs (
    run_id VARCHAR NOT NULL, started_ns BIGINT NOT NULL, finished_ns BIGINT NOT NULL,
    kind VARCHAR NOT NULL, status VARCHAR NOT NULL, message VARCHAR NOT NULL
);
CREATE TABLE IF NOT EXISTS schema_meta (key VARCHAR NOT NULL PRIMARY KEY, value VARCHAR NOT NULL);
"#;
const MIGRATION_V3: &str = r#"
BEGIN TRANSACTION;
CREATE OR REPLACE TABLE kline_bars AS
SELECT * EXCLUDE (rn) FROM (
    SELECT *, row_number() OVER (
        PARTITION BY symbol, duration_ns, datetime_ns
        ORDER BY updated_ns DESC, rowid DESC
    ) AS rn
    FROM kline_bars
) WHERE rn = 1;
CREATE OR REPLACE TABLE series_state AS
SELECT * EXCLUDE (rn) FROM (
    SELECT *, row_number() OVER (
        PARTITION BY symbol, duration_ns
        ORDER BY last_run_ns DESC, rowid DESC
    ) AS rn
    FROM series_state
) WHERE rn = 1;
COMMIT;
"#;
const INDEXES_V3: &str = r#"
DROP INDEX IF EXISTS kline_bars_lookup;
DROP INDEX IF EXISTS series_state_lookup;
CREATE UNIQUE INDEX IF NOT EXISTS kline_bars_unique ON kline_bars(symbol, duration_ns, datetime_ns);
CREATE UNIQUE INDEX IF NOT EXISTS series_state_unique ON series_state(symbol, duration_ns);
INSERT OR REPLACE INTO schema_meta(key, value) VALUES ('schema_version', '3');
"#;

pub struct SeriesState<'a> {
    pub symbol: &'a str,
    pub duration_ns: i64,
    pub earliest_ns: i64,
    pub latest_ns: i64,
    pub complete_before_ns: i64,
    pub history_complete: bool,
    pub status: &'a str,
    pub last_error: &'a str,
}

#[derive(Debug, Clone, Default)]
pub struct SeriesStateInfo {
    pub symbol: String,
    pub duration_ns: i64,
    pub earliest_ns: i64,
    pub latest_ns: i64,
    pub complete_before_ns: i64,
    pub history_complete: bool,
    pub status: String,
    pub last_error: String,
}

#[derive(Clone)]
pub struct ArchiveDb {
    path: PathBuf,
    bin: String,
    lock: Arc<Mutex<()>>,
    status_cache: Arc<Mutex<Option<(u64, u64)>>>,
}

fn resolve_duckdb_bin(bin: Option<String>) -> String {
    bin.filter(|value| !value.is_empty())
        .or_else(|| std::env::var("TQSDK_DUCKDB_BIN").ok())
        .unwrap_or_else(|| "duckdb".to_string())
}

impl ArchiveDb {
    pub fn new(path: impl Into<PathBuf>, bin: Option<String>) -> Self {
        Self {
            path: path.into(),
            bin: resolve_duckdb_bin(bin),
            lock: Arc::new(Mutex::new(())),
            status_cache: Arc::new(Mutex::new(None)),
        }
    }

    pub fn path(&self) -> &Path {
        &self.path
    }

    fn run(&self, sql: &str) -> Result<String, String> {
        let _guard = self
            .lock
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        self.run_locked(sql)
    }

    fn run_locked(&self, sql: &str) -> Result<String, String> {
        if let Some(parent) = self.path.parent()
            && !parent.as_os_str().is_empty()
        {
            std::fs::create_dir_all(parent).map_err(|error| error.to_string())?;
        }
        let mut child = Command::new(&self.bin)
            .arg("-json")
            .arg("-no-agent")
            .arg(&self.path)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .spawn()
            .map_err(|error| format!("duckdb {}: {error}", self.bin))?;
        let write_error = child.stdin.take().and_then(|mut stdin| {
            let result = stdin
                .write_all(sql.as_bytes())
                .err()
                .map(|error| format!("duckdb stdin: {error}"));
            drop(stdin);
            result
        });
        if let Some(error) = write_error {
            let _ = child.kill();
            let _ = child.wait();
            return Err(error);
        }
        let mut stdout = child.stdout.take().ok_or("duckdb stdout pipe missing")?;
        let mut stderr = child.stderr.take().ok_or("duckdb stderr pipe missing")?;
        let stdout_handle = std::thread::spawn(move || {
            let mut buffer = Vec::new();
            let _ = stdout.read_to_end(&mut buffer);
            buffer
        });
        let stderr_handle = std::thread::spawn(move || {
            let mut buffer = Vec::new();
            let _ = stderr.read_to_end(&mut buffer);
            buffer
        });
        let timeout_secs = std::env::var("TQSDK_DUCKDB_TIMEOUT_SECS")
            .ok()
            .and_then(|value| value.parse::<u64>().ok())
            .filter(|value| *value > 0)
            .unwrap_or(300);
        let deadline = Instant::now() + Duration::from_secs(timeout_secs);
        let status = loop {
            match child
                .try_wait()
                .map_err(|error| format!("duckdb wait: {error}"))?
            {
                Some(status) => break status,
                None => {
                    if Instant::now() >= deadline {
                        let _ = child.kill();
                        let _ = child.wait();
                        let _ = stdout_handle.join();
                        let _ = stderr_handle.join();
                        return Err(format!("duckdb command timed out after {timeout_secs}s"));
                    }
                    std::thread::sleep(Duration::from_millis(10));
                }
            }
        };
        let stdout = stdout_handle
            .join()
            .map_err(|_| "duckdb stdout reader panicked".to_string())?;
        let stderr = stderr_handle
            .join()
            .map_err(|_| "duckdb stderr reader panicked".to_string())?;
        if !status.success() {
            return Err(String::from_utf8_lossy(&stderr).trim().to_string());
        }
        Ok(String::from_utf8_lossy(&stdout).to_string())
    }

    pub fn initialize(&self) -> Result<(), String> {
        self.run(SCHEMA)?;
        let version = self
            .query_json("SELECT value FROM schema_meta WHERE key='schema_version' LIMIT 1")
            .ok()
            .and_then(|rows| rows.first().and_then(|row| row.get("value")).cloned())
            .and_then(|value| value.as_str().map(str::to_string))
            .and_then(|value| value.parse::<u32>().ok())
            .unwrap_or(0);
        if version < 3 {
            self.run(MIGRATION_V3)?;
        }
        self.run(INDEXES_V3)?;
        let _guard = self
            .lock
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        if let Ok(counts) = self.status_counts_locked()
            && let Ok(mut cache) = self.status_cache.lock()
        {
            *cache = Some(counts);
        }
        Ok(())
    }

    pub fn query_json(&self, sql: &str) -> Result<Vec<Value>, String> {
        let text = self.run(sql)?;
        if text.trim().is_empty() {
            return Ok(Vec::new());
        }
        serde_json::from_str(&text).map_err(|error| format!("decode duckdb JSON: {error}"))
    }

    fn status_counts_locked(&self) -> Result<(u64, u64), String> {
        let text = self.run_locked(
            "SELECT (SELECT count(*) FROM kline_bars) AS rows, \
             (SELECT count(*) FROM series_state) AS series",
        )?;
        let rows: Vec<Value> = if text.trim().is_empty() {
            Vec::new()
        } else {
            serde_json::from_str(&text).map_err(|error| format!("decode duckdb JSON: {error}"))?
        };
        let row = rows.first();
        Ok((
            row.and_then(|row| row.get("rows"))
                .and_then(Value::as_u64)
                .unwrap_or(0),
            row.and_then(|row| row.get("series"))
                .and_then(Value::as_u64)
                .unwrap_or(0),
        ))
    }

    pub fn status(&self, memory_limit: &str, temp_directory: &str, max_temp: &str) -> Value {
        let mut fresh = false;
        let counts = match self.lock.try_lock() {
            Ok(_guard) => match self.status_counts_locked() {
                Ok(counts) => {
                    if let Ok(mut cache) = self.status_cache.lock() {
                        *cache = Some(counts);
                    }
                    fresh = true;
                    Some(counts)
                }
                Err(_) => self.status_cache.lock().ok().and_then(|cache| *cache),
            },
            Err(_) => self.status_cache.lock().ok().and_then(|cache| *cache),
        };
        let (rows, series) = counts.map_or((Value::Null, Value::Null), |(rows, series)| {
            (json!(rows), json!(series))
        });
        json!({
            "ok": true,
            "path": self.path.display().to_string(),
            "detailed": true,
            "memory_limit": memory_limit,
            "temp_directory": temp_directory,
            "max_temp_directory_size": max_temp,
            "schema_version": SCHEMA_VERSION,
            "kline_rows": rows,
            "kline_series": series,
            "cached": !fresh,
        })
    }

    pub fn export_database(&self, destination: &Path) -> Result<(), String> {
        if destination.exists() {
            let entries = std::fs::read_dir(destination).map_err(|error| {
                format!("inspect backup dir {}: {error}", destination.display())
            })?;
            let count = entries.count();
            if count > 0 {
                return Err(format!(
                    "backup destination {} already exists and is not empty",
                    destination.display()
                ));
            }
            std::fs::remove_dir(destination)
                .map_err(|error| format!("remove empty backup dir: {error}"))?;
        }
        if let Some(parent) = destination.parent()
            && !parent.as_os_str().is_empty()
        {
            std::fs::create_dir_all(parent)
                .map_err(|error| format!("create backup parent: {error}"))?;
        }
        let escaped = destination.display().to_string().replace('\'', "''");
        self.run(&format!("EXPORT DATABASE '{escaped}' (FORMAT PARQUET);"))?;
        Ok(())
    }

    /// Validate and restore a DuckDB `EXPORT DATABASE` directory into a new
    /// database file. The restore is staged into a temporary database and
    /// renamed into place only after schema/count verification. If the target
    /// already exists and `force` is set, it is preserved as a sibling
    /// `.pre-restore-<stamp>` file.
    pub fn restore_database(
        backup: &Path,
        target: &Path,
        force: bool,
        bin: Option<String>,
    ) -> Result<Value, String> {
        if !backup.is_dir() {
            return Err(format!("backup directory not found: {}", backup.display()));
        }
        if !backup.join("schema.sql").is_file() {
            return Err(format!(
                "backup directory {} is missing schema.sql",
                backup.display()
            ));
        }
        let has_parquet = std::fs::read_dir(backup)
            .map_err(|error| format!("read backup directory: {error}"))?
            .filter_map(Result::ok)
            .any(|entry| entry.file_name().to_string_lossy().ends_with(".parquet"));
        if !has_parquet {
            return Err(format!(
                "backup directory {} contains no parquet export files",
                backup.display()
            ));
        }
        if target.exists() && !force {
            return Err(format!(
                "restore target {} already exists; pass --force to replace it",
                target.display()
            ));
        }
        if let Some(parent) = target.parent()
            && !parent.as_os_str().is_empty()
        {
            std::fs::create_dir_all(parent)
                .map_err(|error| format!("create restore parent: {error}"))?;
        }
        let stamp = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|duration| duration.as_millis())
            .unwrap_or(0);
        let file_name = target
            .file_name()
            .and_then(|name| name.to_str())
            .unwrap_or("archive.duckdb");
        let temp = target.with_file_name(format!(
            "{file_name}.restore-{}-{stamp}",
            std::process::id()
        ));
        let _ = std::fs::remove_file(&temp);
        let escaped_backup = backup.display().to_string().replace('\'', "''");
        let db = ArchiveDb::new(temp.clone(), bin);
        let restore_result = (|| -> Result<Value, String> {
            db.run(&format!("IMPORT DATABASE '{escaped_backup}';"))?;
            db.initialize()?;
            let version_text =
                db.run("SELECT value FROM schema_meta WHERE key='schema_version' LIMIT 1")?;
            let version = serde_json::from_str::<Vec<Value>>(&version_text)
                .ok()
                .and_then(|rows| rows.first().cloned())
                .and_then(|row| row.get("value").cloned())
                .and_then(|value| value.as_str().map(str::to_string))
                .and_then(|value| value.parse::<u32>().ok())
                .unwrap_or(0);
            if version < 3 {
                return Err(format!(
                    "restored database schema version {version} is too old"
                ));
            }
            let count = |table: &str| -> Result<u64, String> {
                let text = db.run(&format!("SELECT count(*) AS n FROM {table};"))?;
                Ok(serde_json::from_str::<Vec<Value>>(&text)
                    .ok()
                    .and_then(|rows| rows.first().cloned())
                    .and_then(|row| row.get("n").cloned())
                    .and_then(|value| value.as_u64())
                    .unwrap_or(0))
            };
            let kline_rows = count("kline_bars")?;
            let kline_series = count("series_state")?;
            Ok(json!({
                "schema_version": version.to_string(),
                "kline_rows": kline_rows,
                "kline_series": kline_series,
            }))
        })();
        let verified = match restore_result {
            Ok(value) => value,
            Err(error) => {
                let _ = std::fs::remove_file(&temp);
                let _ = std::fs::remove_file(temp.with_extension("wal"));
                return Err(error);
            }
        };
        let mut previous = None;
        let old_path = if target.exists() {
            let old = target.with_file_name(format!("{file_name}.pre-restore-{stamp}"));
            std::fs::rename(target, &old)
                .map_err(|error| format!("move existing database aside: {error}"))?;
            previous = Some(old.display().to_string());
            Some(old)
        } else {
            None
        };
        if let Err(error) = std::fs::rename(&temp, target) {
            if let Some(old) = &old_path {
                let _ = std::fs::rename(old, target);
            }
            let _ = std::fs::remove_file(&temp);
            return Err(format!("activate restored database: {error}"));
        }
        for suffix in [".wal", ".tmp"] {
            let sidecar = PathBuf::from(format!("{}{suffix}", temp.display()));
            let _ = std::fs::remove_file(sidecar);
        }
        Ok(json!({
            "ok": true,
            "backup": backup.display().to_string(),
            "db": target.display().to_string(),
            "schema_version": verified["schema_version"],
            "kline_rows": verified["kline_rows"],
            "kline_series": verified["kline_series"],
            "previous_db": previous,
        }))
    }

    pub fn page_before(
        &self,
        symbol: &str,
        duration_ns: i64,
        before_ns: i64,
        limit: usize,
    ) -> Result<(Vec<Value>, bool), String> {
        let sql = format!(
            "SELECT datetime_ns, open, high, low, close, volume, open_oi, close_oi \
             FROM (SELECT datetime_ns, open, high, low, close, volume, open_oi, close_oi, \
             row_number() OVER (PARTITION BY symbol, duration_ns, datetime_ns \
             ORDER BY updated_ns DESC, rowid DESC) AS rn FROM kline_bars \
             WHERE symbol={} AND duration_ns={} AND datetime_ns<{}) \
             WHERE rn=1 ORDER BY datetime_ns DESC LIMIT {}",
            quote(symbol),
            duration_ns,
            before_ns,
            limit + 1
        );
        let mut rows = self.query_json(&sql)?;
        let has_more = rows.len() > limit;
        rows.truncate(limit);
        rows.reverse();
        Ok((rows.into_iter().map(bar).collect(), has_more))
    }

    pub fn page_range(
        &self,
        symbol: &str,
        duration_ns: i64,
        start_ns: i64,
        end_ns: i64,
        limit: usize,
    ) -> Result<Vec<Value>, String> {
        let end = if end_ns > 0 { end_ns } else { i64::MAX };
        let sql = format!(
            "SELECT datetime_ns, open, high, low, close, volume, open_oi, close_oi \
             FROM (SELECT datetime_ns, open, high, low, close, volume, open_oi, close_oi, \
             row_number() OVER (PARTITION BY symbol, duration_ns, datetime_ns \
             ORDER BY updated_ns DESC, rowid DESC) AS rn FROM kline_bars \
             WHERE symbol={} AND duration_ns={} AND datetime_ns>={} AND datetime_ns<{}) \
             WHERE rn=1 ORDER BY datetime_ns ASC LIMIT {}",
            quote(symbol),
            duration_ns,
            start_ns,
            end,
            limit
        );
        Ok(self.query_json(&sql)?.into_iter().map(bar).collect())
    }

    pub fn upsert_series_state(&self, state: &SeriesState<'_>) -> Result<(), String> {
        let sql = format!(
            "BEGIN TRANSACTION; \
             DELETE FROM series_state WHERE symbol={} AND duration_ns={}; \
             INSERT INTO series_state(symbol,duration_ns,earliest_ns,latest_ns,complete_before_ns,history_complete,last_probe_ns,status,last_error,last_run_ns) \
             VALUES ({},{},{},{},{},{},0,{},{},{}); \
             COMMIT;",
            quote(state.symbol),
            state.duration_ns,
            quote(state.symbol),
            state.duration_ns,
            state.earliest_ns,
            state.latest_ns,
            state.complete_before_ns,
            state.history_complete,
            quote(state.status),
            quote(state.last_error),
            now_ns()
        );
        self.run(&sql).map(|_| ())
    }

    pub fn series_state(
        &self,
        symbol: &str,
        duration_ns: i64,
    ) -> Result<Option<SeriesStateInfo>, String> {
        let rows = self.query_json(&format!(
            "SELECT symbol, duration_ns, earliest_ns, latest_ns, complete_before_ns, \
             history_complete, status, last_error FROM series_state \
             WHERE symbol={} AND duration_ns={} LIMIT 1",
            quote(symbol),
            duration_ns
        ))?;
        Ok(rows.into_iter().next().map(|row| SeriesStateInfo {
            symbol: row
                .get("symbol")
                .and_then(Value::as_str)
                .unwrap_or(symbol)
                .to_string(),
            duration_ns: row
                .get("duration_ns")
                .and_then(Value::as_i64)
                .unwrap_or(duration_ns),
            earliest_ns: row.get("earliest_ns").and_then(Value::as_i64).unwrap_or(0),
            latest_ns: row.get("latest_ns").and_then(Value::as_i64).unwrap_or(0),
            complete_before_ns: row
                .get("complete_before_ns")
                .and_then(Value::as_i64)
                .unwrap_or(0),
            history_complete: row
                .get("history_complete")
                .and_then(Value::as_bool)
                .unwrap_or(false),
            status: row
                .get("status")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_string(),
            last_error: row
                .get("last_error")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_string(),
        }))
    }

    pub fn bar_bounds(&self, symbol: &str, duration_ns: i64) -> Result<(i64, i64), String> {
        let rows = self.query_json(&format!(
            "SELECT coalesce(min(datetime_ns), 0) AS earliest, \
             coalesce(max(datetime_ns), 0) AS latest FROM kline_bars \
             WHERE symbol={} AND duration_ns={}",
            quote(symbol),
            duration_ns
        ))?;
        let row = rows.first();
        Ok((
            row.and_then(|row| row.get("earliest"))
                .and_then(Value::as_i64)
                .unwrap_or(0),
            row.and_then(|row| row.get("latest"))
                .and_then(Value::as_i64)
                .unwrap_or(0),
        ))
    }

    pub fn all_bars(&self, symbol: &str, duration_ns: i64) -> Result<Vec<Value>, String> {
        self.bars_from(symbol, duration_ns, 0)
    }

    pub fn bars_from(
        &self,
        symbol: &str,
        duration_ns: i64,
        from_ns: i64,
    ) -> Result<Vec<Value>, String> {
        let sql = format!(
            "SELECT datetime_ns, open, high, low, close, volume, open_oi, close_oi \
             FROM kline_bars WHERE symbol={} AND duration_ns={} AND datetime_ns >= {} \
             ORDER BY datetime_ns ASC",
            quote(symbol),
            duration_ns,
            from_ns
        );
        Ok(self.query_json(&sql)?.into_iter().map(bar).collect())
    }

    pub fn coverage(&self, symbol: &str, duration_ns: i64) -> Result<Value, String> {
        let sql = format!(
            "SELECT symbol, duration_ns, earliest_ns, latest_ns, complete_before_ns, \
             history_complete, last_probe_ns, status, last_error, last_run_ns FROM series_state \
             WHERE symbol={} AND duration_ns={} ORDER BY last_run_ns DESC, rowid DESC LIMIT 1",
            quote(symbol),
            duration_ns
        );
        Ok(self
            .query_json(&sql)?
            .into_iter()
            .next()
            .unwrap_or_else(|| {
                json!({
                    "symbol": symbol, "duration_ns": duration_ns, "earliest_ns": 0,
                    "latest_ns": 0, "complete_before_ns": 0, "history_complete": false,
                    "last_probe_ns": 0, "status": "missing", "last_error": "", "last_run_ns": 0
                })
            }))
    }

    pub fn completed_series(&self) -> Result<BTreeSet<(String, i64)>, String> {
        let rows = self.query_json(
            "SELECT symbol, duration_ns FROM series_state WHERE history_complete = TRUE",
        )?;
        let mut completed = BTreeSet::new();
        for row in rows {
            let Some(symbol) = row.get("symbol").and_then(Value::as_str) else {
                continue;
            };
            let Some(duration) = row.get("duration_ns").and_then(Value::as_i64) else {
                continue;
            };
            completed.insert((symbol.to_string(), duration));
        }
        Ok(completed)
    }

    pub fn bars_upsert_json(&self, rows: &[Value], source: &str) -> Result<usize, String> {
        if rows.is_empty() {
            return Ok(0);
        }
        let mut csv = String::with_capacity(rows.len().saturating_mul(96));
        let updated = now_ns();
        let mut count = 0usize;
        for row in rows {
            let symbol = row
                .get("symbol")
                .and_then(Value::as_str)
                .unwrap_or_default();
            let duration = row.get("duration_ns").and_then(Value::as_i64).unwrap_or(0);
            let bar = row.get("bar").unwrap_or(row);
            let datetime = bar.get("datetime").and_then(Value::as_i64).unwrap_or(0);
            if symbol.is_empty() || duration <= 0 {
                continue;
            }
            let number = |key: &str| {
                bar.get(key)
                    .and_then(Value::as_f64)
                    .filter(|value| value.is_finite())
                    .map(|value| value.to_string())
                    .unwrap_or_default()
            };
            let integer = |key: &str| {
                bar.get(key)
                    .and_then(Value::as_i64)
                    .unwrap_or(0)
                    .to_string()
            };
            push_csv_field(&mut csv, symbol);
            csv.push(',');
            csv.push_str(&duration.to_string());
            csv.push(',');
            csv.push_str(&datetime.to_string());
            for value in [
                number("open"),
                number("high"),
                number("low"),
                number("close"),
            ] {
                csv.push(',');
                csv.push_str(&value);
            }
            for value in [integer("volume"), integer("open_oi"), integer("close_oi")] {
                csv.push(',');
                csv.push_str(&value);
            }
            csv.push(',');
            push_csv_field(&mut csv, source);
            csv.push(',');
            csv.push_str(&updated.to_string());
            csv.push('\n');
            count += 1;
        }
        if count == 0 {
            return Ok(0);
        }
        let path = write_private_temp_csv("bars", &csv)?;
        let sql = format!(
            "BEGIN TRANSACTION; \
             CREATE OR REPLACE TEMP TABLE _bar_import ( \
               symbol VARCHAR NOT NULL, duration_ns BIGINT NOT NULL, datetime_ns BIGINT NOT NULL, \
               open DOUBLE NOT NULL, high DOUBLE NOT NULL, low DOUBLE NOT NULL, close DOUBLE NOT NULL, \
               volume UBIGINT NOT NULL, open_oi UBIGINT NOT NULL, close_oi UBIGINT NOT NULL, \
               source VARCHAR NOT NULL, updated_ns BIGINT NOT NULL); \
             COPY _bar_import FROM {} (FORMAT CSV, HEADER false, NULL ''); \
             INSERT OR REPLACE INTO kline_bars \
             SELECT symbol, duration_ns, datetime_ns, open, high, low, close, volume, \
                    open_oi, close_oi, source, updated_ns \
             FROM (SELECT *, row_number() OVER ( \
                     PARTITION BY symbol, duration_ns, datetime_ns \
                     ORDER BY updated_ns DESC, rowid DESC) AS rn \
                   FROM _bar_import) i \
             WHERE i.rn = 1; \
             COMMIT;",
            quote(&path.display().to_string())
        );
        let result = self.run(&sql);
        let _ = std::fs::remove_file(&path);
        result?;
        Ok(count)
    }

    pub fn write_ticks_json(
        &self,
        ticks_dir: &Path,
        ticks: &[Value],
    ) -> Result<(usize, usize), String> {
        use std::collections::BTreeMap;

        let mut groups: BTreeMap<(String, String, String), Vec<&Value>> = BTreeMap::new();
        for tick in ticks {
            let symbol = tick
                .get("instrument_id")
                .and_then(Value::as_str)
                .unwrap_or_default();
            let datetime = tick
                .get("datetime")
                .and_then(Value::as_str)
                .unwrap_or_default();
            if symbol.is_empty() || datetime.is_empty() {
                continue;
            }
            let exchange = tqsdk_tq::normalize::exchange_from_symbol(symbol);
            let year = datetime.get(..4).unwrap_or("unknown");
            let month = datetime.get(5..7).unwrap_or("unknown");
            groups
                .entry((exchange.to_string(), year.to_string(), month.to_string()))
                .or_default()
                .push(tick);
        }
        let mut files = 0usize;
        let mut accepted = 0usize;
        let stamp = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|duration| duration.as_micros())
            .unwrap_or(0);
        for (index, ((exchange, year, month), group)) in groups.iter().enumerate() {
            let dir = ticks_dir
                .join(format!("exchange={exchange}"))
                .join(format!("year={year}"))
                .join(format!("month={month}"));
            std::fs::create_dir_all(&dir).map_err(|error| error.to_string())?;
            let file = dir.join(format!("part-{stamp}-{index:06}.parquet"));
            let mut csv = String::with_capacity(group.len().saturating_mul(256));
            for tick in group {
                csv.push_str(&tick_csv(tick));
                csv.push('\n');
            }
            if csv.is_empty() {
                continue;
            }
            let csv_path = write_private_temp_csv("ticks", &csv)?;
            let temp_parquet = dir.join(format!(".part-{stamp}-{index:06}.parquet.tmp"));
            let mut sql = String::from(
                "CREATE OR REPLACE TEMP TABLE _tick_import (\
                 datetime VARCHAR, symbol VARCHAR, last_price DOUBLE, highest DOUBLE, \
                 lowest DOUBLE, open DOUBLE, close DOUBLE, pre_close DOUBLE, \
                 pre_settlement DOUBLE, average DOUBLE, turnover DOUBLE, \
                 open_interest DOUBLE, volume UBIGINT, \
                 bid_price1 DOUBLE, bid_price2 DOUBLE, bid_price3 DOUBLE, bid_price4 DOUBLE, \
                 bid_price5 DOUBLE, ask_price1 DOUBLE, ask_price2 DOUBLE, ask_price3 DOUBLE, \
                 ask_price4 DOUBLE, ask_price5 DOUBLE, bid_volume1 UBIGINT, bid_volume2 UBIGINT, \
                 bid_volume3 UBIGINT, bid_volume4 UBIGINT, bid_volume5 UBIGINT, \
                 ask_volume1 UBIGINT, ask_volume2 UBIGINT, ask_volume3 UBIGINT, \
                 ask_volume4 UBIGINT, ask_volume5 UBIGINT);",
            );
            sql.push_str(&format!(
                "COPY _tick_import FROM {} (FORMAT CSV, HEADER false, NULL '');",
                quote(&csv_path.display().to_string())
            ));
            sql.push_str(&format!(
                "COPY _tick_import TO {} (FORMAT PARQUET);",
                quote(&temp_parquet.display().to_string())
            ));
            let result = self.run(&sql);
            let _ = std::fs::remove_file(&csv_path);
            if let Err(error) = result {
                let _ = std::fs::remove_file(&temp_parquet);
                return Err(error);
            }
            if let Err(error) = std::fs::rename(&temp_parquet, &file) {
                let _ = std::fs::remove_file(&temp_parquet);
                return Err(error.to_string());
            }
            files += 1;
            accepted += group.len();
        }
        Ok((accepted, files))
    }

    pub fn compact_ticks(&self, ticks_dir: &Path) -> Result<(usize, usize), String> {
        use std::path::PathBuf;

        let mut partitions: Vec<PathBuf> = Vec::new();
        collect_partitions(ticks_dir, &mut partitions)?;
        let mut compacted = 0usize;
        let mut removed = 0usize;
        for dir in partitions {
            let mut files: Vec<PathBuf> = std::fs::read_dir(&dir)
                .map_err(|error| error.to_string())?
                .filter_map(Result::ok)
                .map(|entry| entry.path())
                .filter(|path| {
                    path.extension().is_some_and(|ext| ext == "parquet")
                        && path
                            .file_name()
                            .and_then(|name| name.to_str())
                            .is_some_and(|name| !name.starts_with('.'))
                })
                .collect();
            if files.len() <= 1 {
                continue;
            }
            files.sort();
            let stamp = std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|duration| duration.as_micros())
                .unwrap_or(0);
            let temp = dir.join(format!(
                ".compact-{stamp}-{}.parquet.tmp",
                std::process::id()
            ));
            let mut sql = String::from(
                "CREATE OR REPLACE TEMP TABLE _compact_ticks AS SELECT * FROM read_parquet([",
            );
            for (index, file) in files.iter().enumerate() {
                if index > 0 {
                    sql.push_str(", ");
                }
                sql.push_str(&quote(&file.display().to_string()));
            }
            sql.push_str("], union_by_name=true);");
            sql.push_str(&format!(
                "COPY _compact_ticks TO {} (FORMAT PARQUET);",
                quote(&temp.display().to_string())
            ));
            let result = self.run(&sql);
            if let Err(error) = result {
                let _ = std::fs::remove_file(&temp);
                return Err(error);
            }
            let final_path = dir.join(format!("part-{stamp}-compact.parquet"));
            if let Err(error) = std::fs::rename(&temp, &final_path) {
                let _ = std::fs::remove_file(&temp);
                return Err(error.to_string());
            }
            // New compacted file is durable before old files are removed.
            for file in &files {
                std::fs::remove_file(file).map_err(|error| error.to_string())?;
                removed += 1;
            }
            compacted += 1;
        }
        Ok((compacted, removed))
    }

    pub fn read_ticks(
        &self,
        ticks_dir: &Path,
        symbol: &str,
        limit: usize,
    ) -> Result<Vec<Value>, String> {
        let pattern = format!("{}/**/*.parquet", ticks_dir.display());
        let exchange = tqsdk_tq::normalize::exchange_from_symbol(symbol);
        let sql = format!(
            "SELECT datetime, symbol, last_price, highest, lowest, open, close, pre_close, \
             pre_settlement, average, turnover, open_interest, volume, \
             bid_price1,bid_price2,bid_price3,bid_price4,bid_price5, \
             ask_price1,ask_price2,ask_price3,ask_price4,ask_price5, \
             bid_volume1,bid_volume2,bid_volume3,bid_volume4,bid_volume5, \
             ask_volume1,ask_volume2,ask_volume3,ask_volume4,ask_volume5 \
             FROM read_parquet({}, union_by_name=true, hive_partitioning=true) \
             WHERE symbol={} AND exchange={} \
             ORDER BY datetime DESC LIMIT {}",
            quote(&pattern),
            quote(symbol),
            quote(exchange),
            limit
        );
        let rows = match self.query_json(&sql) {
            Ok(rows) => rows,
            Err(error) if error.contains("No files found") => Vec::new(),
            Err(error) => return Err(error),
        };
        Ok(rows.into_iter().map(tick).collect())
    }
}

fn bar(row: Value) -> Value {
    json!({
        "datetime": row.get("datetime_ns").cloned().unwrap_or(json!(0)),
        "open": row.get("open").cloned().unwrap_or(Value::Null),
        "high": row.get("high").cloned().unwrap_or(Value::Null),
        "low": row.get("low").cloned().unwrap_or(Value::Null),
        "close": row.get("close").cloned().unwrap_or(Value::Null),
        "volume": unsigned(row.get("volume")),
        "open_oi": unsigned(row.get("open_oi")),
        "close_oi": unsigned(row.get("close_oi")),
    })
}

fn tick(row: Value) -> Value {
    let price = |index: usize| {
        row.get(format!("bid_price{index}"))
            .cloned()
            .unwrap_or(Value::Null)
    };
    let ask = |index: usize| {
        row.get(format!("ask_price{index}"))
            .cloned()
            .unwrap_or(Value::Null)
    };
    let bv = |index: usize| {
        row.get(format!("bid_volume{index}"))
            .cloned()
            .unwrap_or(json!(0))
    };
    let av = |index: usize| {
        row.get(format!("ask_volume{index}"))
            .cloned()
            .unwrap_or(json!(0))
    };
    json!({
        "instrument_id": row.get("symbol").cloned().unwrap_or_default(),
        "datetime": row.get("datetime").cloned().unwrap_or_default(),
        "last_price": row.get("last_price").cloned().unwrap_or(Value::Null),
        "highest": row.get("highest").cloned().unwrap_or(Value::Null),
        "lowest": row.get("lowest").cloned().unwrap_or(Value::Null),
        "open": row.get("open").cloned().unwrap_or(Value::Null),
        "close": row.get("close").cloned().unwrap_or(Value::Null),
        "pre_close": row.get("pre_close").cloned().unwrap_or(Value::Null),
        "pre_settlement": row.get("pre_settlement").cloned().unwrap_or(Value::Null),
        "average": row.get("average").cloned().unwrap_or(Value::Null),
        "turnover": row.get("turnover").cloned().unwrap_or(Value::Null),
        "open_interest": row.get("open_interest").cloned().unwrap_or(Value::Null),
        "volume": unsigned(row.get("volume")),
        "bid_price": [price(1), price(2), price(3), price(4), price(5)],
        "ask_price": [ask(1), ask(2), ask(3), ask(4), ask(5)],
        "bid_volume": [unsigned(Some(&bv(1))), unsigned(Some(&bv(2))), unsigned(Some(&bv(3))), unsigned(Some(&bv(4))), unsigned(Some(&bv(5)))],
        "ask_volume": [unsigned(Some(&av(1))), unsigned(Some(&av(2))), unsigned(Some(&av(3))), unsigned(Some(&av(4))), unsigned(Some(&av(5)))],
    })
}

fn unsigned(value: Option<&Value>) -> Value {
    match value {
        Some(Value::Number(number)) => json!(number.as_u64().unwrap_or(0)),
        Some(Value::String(text)) => json!(text.parse::<u64>().unwrap_or(0)),
        _ => json!(0),
    }
}

fn tick_csv(tick: &Value) -> String {
    let text = |key: &str| {
        tick.get(key)
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string()
    };
    let number = |key: &str| {
        tick.get(key)
            .and_then(Value::as_f64)
            .filter(|value| value.is_finite())
            .map(|value| value.to_string())
            .unwrap_or_default()
    };
    let integer = |key: &str| {
        tick.get(key)
            .and_then(Value::as_u64)
            .unwrap_or(0)
            .to_string()
    };
    let array_number = |key: &str, index: usize| {
        tick.get(key)
            .and_then(Value::as_array)
            .and_then(|values| values.get(index))
            .and_then(Value::as_f64)
            .filter(|value| value.is_finite())
            .map(|value| value.to_string())
            .unwrap_or_default()
    };
    let array_unsigned = |key: &str, index: usize| {
        tick.get(key)
            .and_then(Value::as_array)
            .and_then(|values| values.get(index))
            .and_then(Value::as_u64)
            .unwrap_or(0)
            .to_string()
    };
    let mut fields = vec![
        csv_escape(&text("datetime")),
        csv_escape(&text("instrument_id")),
        number("last_price"),
        number("highest"),
        number("lowest"),
        number("open"),
        number("close"),
        number("pre_close"),
        number("pre_settlement"),
        number("average"),
        number("turnover"),
        number("open_interest"),
        integer("volume"),
    ];
    for i in 0..5 {
        fields.push(array_number("bid_price", i));
    }
    for i in 0..5 {
        fields.push(array_number("ask_price", i));
    }
    for i in 0..5 {
        fields.push(array_unsigned("bid_volume", i));
    }
    for i in 0..5 {
        fields.push(array_unsigned("ask_volume", i));
    }
    fields.join(",")
}

fn write_private_temp_csv(kind: &str, content: &str) -> Result<PathBuf, String> {
    let mut last_error = None;
    for _ in 0..8 {
        let sequence = CSV_SEQ.fetch_add(1, Ordering::Relaxed);
        let stamp = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|duration| duration.as_nanos())
            .unwrap_or(0);
        let path = std::env::temp_dir().join(format!(
            "tqsdk-archive-{kind}-{}-{stamp}-{sequence}.csv",
            std::process::id()
        ));
        let mut options = std::fs::OpenOptions::new();
        options.write(true).create_new(true);
        #[cfg(unix)]
        {
            use std::os::unix::fs::OpenOptionsExt;
            options.mode(0o600);
        }
        match options.open(&path) {
            Ok(mut file) => {
                if let Err(error) = file
                    .write_all(content.as_bytes())
                    .and_then(|()| file.flush())
                {
                    let _ = std::fs::remove_file(&path);
                    return Err(format!("write temp csv {}: {error}", path.display()));
                }
                return Ok(path);
            }
            Err(error) if error.kind() == std::io::ErrorKind::AlreadyExists => {
                last_error = Some(error);
            }
            Err(error) => {
                return Err(format!("create temp csv {}: {error}", path.display()));
            }
        }
    }
    Err(format!(
        "create temp csv failed: {}",
        last_error
            .map(|error| error.to_string())
            .unwrap_or_else(|| "unknown".to_string())
    ))
}

fn csv_escape(value: &str) -> String {
    if value
        .chars()
        .any(|character| matches!(character, ',' | '"' | '\n' | '\r'))
    {
        format!("\"{}\"", value.replace('"', "\"\""))
    } else {
        value.to_string()
    }
}

fn push_csv_field(output: &mut String, value: &str) {
    output.push_str(&csv_escape(value));
}

fn quote(value: &str) -> String {
    format!("'{}'", value.replace('\'', "''"))
}

fn now_ns() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|duration| duration.as_nanos() as i64)
        .unwrap_or(0)
}

fn collect_partitions(root: &Path, out: &mut Vec<std::path::PathBuf>) -> Result<(), String> {
    if !root.exists() {
        return Ok(());
    }
    for entry in std::fs::read_dir(root).map_err(|error| error.to_string())? {
        let path = entry.map_err(|error| error.to_string())?.path();
        if path.is_dir() {
            collect_partitions(&path, out)?;
        }
    }
    if std::fs::read_dir(root)
        .map_err(|error| error.to_string())?
        .filter_map(Result::ok)
        .any(|entry| entry.path().extension().is_some_and(|ext| ext == "parquet"))
    {
        out.push(root.to_path_buf());
    }
    Ok(())
}
