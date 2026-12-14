use std::net::SocketAddr;
use std::path::PathBuf;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use serde_json::{Value, json};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tqsdk_archive::db::{ArchiveDb, SeriesState};
use tqsdk_archive::http::router;
use tqsdk_archive::{ArchiveFile, ArchiveSection, TqSection};

struct TestServer {
    addr: SocketAddr,
    db: ArchiveDb,
    root: PathBuf,
    task: tokio::task::JoinHandle<()>,
}

impl Drop for TestServer {
    fn drop(&mut self) {
        self.task.abort();
        std::fs::remove_dir_all(&self.root).ok();
    }
}

async fn start_server() -> TestServer {
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .expect("clock")
        .as_nanos();
    let root =
        std::env::temp_dir().join(format!("tqsdk-archive-http-{}-{stamp}", std::process::id()));
    std::fs::create_dir_all(&root).expect("temp dir");
    let db = ArchiveDb::new(root.join("archive.duckdb"), None);
    db.initialize().expect("initialize archive db");
    db.bars_upsert_json(
        &[
            json!({"symbol":"SHFE.rb2701","duration_ns":60_000_000_000i64,"bar":{
                "datetime":100i64,"open":10.0,"high":12.0,"low":9.0,"close":11.0,
                "volume":5,"open_oi":7,"close_oi":8
            }}),
            json!({"symbol":"SHFE.rb2701","duration_ns":60_000_000_000i64,"bar":{
                "datetime":200i64,"open":11.0,"high":13.0,"low":10.0,"close":12.0,
                "volume":6,"open_oi":8,"close_oi":9
            }}),
            json!({"symbol":"SHFE.rb2701","duration_ns":60_000_000_000i64,"bar":{
                "datetime":300i64,"open":12.0,"high":14.0,"low":11.0,"close":13.0,
                "volume":7,"open_oi":9,"close_oi":10
            }}),
        ],
        "test",
    )
    .expect("insert bars");
    db.upsert_series_state(&SeriesState {
        symbol: "SHFE.rb2701",
        duration_ns: 60_000_000_000,
        earliest_ns: 100,
        latest_ns: 300,
        complete_before_ns: 100,
        history_complete: true,
        status: "ok",
        last_error: "",
    })
    .expect("series state");

    let mut archive = ArchiveSection {
        token: "archive-secret".to_string(),
        db: root.join("archive.duckdb"),
        jobs_file: root.join("jobs.json"),
        ticks_dir: root.join("ticks"),
        tq: TqSection {
            host: "127.0.0.1".to_string(),
            port: "1".to_string(),
            path: "/t/md/front/mobile".to_string(),
            proxy: String::new(),
            backfill_proxies: String::new(),
        },
        ..ArchiveSection::default()
    };
    archive.universe.symbols = vec!["SHFE.rb2701".to_string()];
    let config = ArchiveFile { archive };
    let app = router(db.clone(), config);
    let listener = TcpListener::bind("127.0.0.1:0").await.expect("listener");
    let addr = listener.local_addr().expect("addr");
    let task = tokio::spawn(async move {
        axum::serve(listener, app)
            .await
            .expect("archive test server");
    });
    TestServer {
        addr,
        db,
        root,
        task,
    }
}

async fn request(
    addr: SocketAddr,
    method: &str,
    path: &str,
    token: Option<&str>,
    body: Option<&Value>,
) -> (u16, Value) {
    let mut stream = TcpStream::connect(addr).await.expect("connect");
    let payload = body.map(|value| value.to_string()).unwrap_or_default();
    let mut head = format!("{method} {path} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n");
    if let Some(token) = token {
        head.push_str(&format!("Authorization: Bearer {token}\r\n"));
    }
    if body.is_some() {
        head.push_str("Content-Type: application/json\r\n");
        head.push_str(&format!("Content-Length: {}\r\n", payload.len()));
    }
    head.push_str("\r\n");
    stream.write_all(head.as_bytes()).await.expect("write head");
    if body.is_some() {
        stream
            .write_all(payload.as_bytes())
            .await
            .expect("write body");
    }
    let mut response = Vec::new();
    stream.read_to_end(&mut response).await.expect("read");
    let text = String::from_utf8_lossy(&response).to_string();
    let (headers, body) = text.split_once("\r\n\r\n").unwrap_or(("", ""));
    let status = headers
        .split_whitespace()
        .nth(1)
        .and_then(|value| value.parse().ok())
        .unwrap_or(0);
    let value = serde_json::from_str(body).unwrap_or(Value::Null);
    (status, value)
}

async fn wait_job(addr: SocketAddr, id: &str, expected: &[&str]) -> Value {
    for _ in 0..150 {
        let (status, job) = request(
            addr,
            "GET",
            &format!("/v1/jobs/{id}"),
            Some("archive-secret"),
            None,
        )
        .await;
        assert_eq!(status, 200);
        if job["state"]
            .as_str()
            .is_some_and(|state| expected.contains(&state))
        {
            return job;
        }
        tokio::time::sleep(Duration::from_millis(50)).await;
    }
    panic!("job {id} did not reach {expected:?}");
}

#[tokio::test]
async fn archive_http_serves_klines_coverage_ticks_and_auth() {
    let server = start_server().await;

    let (status, _) = request(server.addr, "GET", "/healthz", None, None).await;
    assert_eq!(status, 200);

    let (status, _) = request(
        server.addr,
        "GET",
        "/v1/klines?symbol=SHFE.rb2701&duration_ns=60000000000&before_ns=400&limit=2",
        None,
        None,
    )
    .await;
    assert_eq!(status, 401);

    let (status, body) = request(
        server.addr,
        "GET",
        "/v1/klines?symbol=SHFE.rb2701&duration_ns=60000000000&before_ns=400&limit=2",
        Some("archive-secret"),
        None,
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["source"], "archive");
    assert_eq!(body["has_more"], true);
    assert_eq!(body["next_before"], 200);
    assert_eq!(body["bars"].as_array().map(Vec::len), Some(2));
    assert_eq!(body["bars"][0]["datetime"], 200);
    assert_eq!(body["bars"][1]["datetime"], 300);

    let (status, _) = request(
        server.addr,
        "GET",
        "/v1/klines?symbol=SHFE.rb2701&duration_ns=60000000000&before_ns=0&limit=2",
        Some("archive-secret"),
        None,
    )
    .await;
    assert_eq!(status, 400);

    let (status, body) = request(
        server.addr,
        "GET",
        "/v1/coverage?symbol=SHFE.rb2701&duration_ns=60000000000",
        Some("archive-secret"),
        None,
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["history_complete"], true);
    assert_eq!(body["status"], "ok");

    let completed = server.db.completed_series().expect("completed series");
    assert!(completed.contains(&("SHFE.rb2701".to_string(), 60_000_000_000)));

    let tick = json!({
        "instrument_id": "SHFE.rb2701",
        "datetime": "2026-12-13 10:00:00.000000",
        "last_price": 3800.0,
        "volume": 42,
        "bid_price": [3799.0, null, null, null, null],
        "ask_price": [3801.0, null, null, null, null],
        "bid_volume": [1, 0, 0, 0, 0],
        "ask_volume": [2, 0, 0, 0, 0]
    });
    let (status, body) = request(
        server.addr,
        "POST",
        "/v1/ticks/ingest",
        Some("archive-secret"),
        Some(&json!({"ticks": [tick]})),
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["accepted"], 1);

    let (status, body) = request(
        server.addr,
        "GET",
        "/v1/ticks?symbol=SHFE.rb2701&limit=10",
        Some("archive-secret"),
        None,
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["ticks"][0]["instrument_id"], "SHFE.rb2701");
    assert_eq!(body["ticks"][0]["last_price"], 3800.0);
    assert_eq!(body["ticks"][0]["bid_price"][0], 3799.0);
}

#[tokio::test]
async fn archive_http_jobs_persist_progress_and_resume_completed_series() {
    let server = start_server().await;

    let (status, job) = request(
        server.addr,
        "POST",
        "/v1/jobs",
        Some("archive-secret"),
        Some(&json!({
            "kind": "backfill",
            "params": {
                "symbol": ["SHFE.rb2701"],
                "period": "1m",
                "workers": 1,
                "resume": true
            }
        })),
    )
    .await;
    assert_eq!(status, 200, "{job}");
    let id = job["id"].as_str().expect("job id").to_string();
    let skipped = wait_job(server.addr, &id, &["done"]).await;
    assert!(
        skipped["message"]
            .as_str()
            .is_some_and(|message| message.contains("resume skipped 1")),
        "{skipped}"
    );
    assert_eq!(skipped["progress"]["completed"], 0);
    assert_eq!(skipped["progress"]["total"], 0);

    let import_file = server.root.join("import.json");
    std::fs::write(
        &import_file,
        json!({"bars":[{
            "datetime": 500i64, "open": 13.0, "high": 15.0, "low": 12.0, "close": 14.0,
            "volume": 8, "open_oi": 10, "close_oi": 11
        }]})
        .to_string(),
    )
    .expect("write import file");
    let (status, job) = request(
        server.addr,
        "POST",
        "/v1/jobs",
        Some("archive-secret"),
        Some(&json!({
            "kind": "import",
            "params": {
                "symbol": "SHFE.rb2701",
                "period": "1m",
                "file": import_file.display().to_string(),
                "source": "test-import"
            }
        })),
    )
    .await;
    assert_eq!(status, 200, "{job}");
    let import_id = job["id"].as_str().expect("job id").to_string();
    let done = wait_job(server.addr, &import_id, &["done"]).await;
    assert_eq!(done["message"], "imported 1 bars");

    let (status, list) =
        request(server.addr, "GET", "/v1/jobs", Some("archive-secret"), None).await;
    assert_eq!(status, 200);
    assert_eq!(list["jobs"].as_array().map(Vec::len), Some(2));

    let stored: Value = serde_json::from_str(
        &std::fs::read_to_string(server.root.join("jobs.json")).expect("jobs file"),
    )
    .expect("jobs json");
    assert_eq!(stored["seq"], 2);
    assert_eq!(stored["jobs"].as_array().map(Vec::len), Some(2));

    let (status, _) = request(
        server.addr,
        "GET",
        "/v1/jobs/missing",
        Some("archive-secret"),
        None,
    )
    .await;
    assert_eq!(status, 404);

    let (status, _) = request(
        server.addr,
        "POST",
        "/v1/jobs/missing/cancel",
        Some("archive-secret"),
        None,
    )
    .await;
    assert_eq!(status, 404);

    let _ = server.db;
}

#[tokio::test]
async fn archive_http_cancels_retrying_backfill_and_controls_tick_service() {
    let server = start_server().await;

    let (status, job) = request(
        server.addr,
        "POST",
        "/v1/jobs",
        Some("archive-secret"),
        Some(&json!({
            "kind": "backfill",
            "params": {
                "symbol": ["SHFE.rb2701"],
                "period": "1m",
                "workers": 1,
                "max_pages": 1
            }
        })),
    )
    .await;
    assert_eq!(status, 200, "{job}");
    let id = job["id"].as_str().expect("job id").to_string();
    let (status, _) = request(
        server.addr,
        "POST",
        &format!("/v1/jobs/{id}/cancel"),
        Some("archive-secret"),
        None,
    )
    .await;
    assert_eq!(status, 200);
    let cancelled = wait_job(server.addr, &id, &["cancelled"]).await;
    assert_eq!(cancelled["state"], "cancelled");

    let (status, body) = request(
        server.addr,
        "GET",
        "/v1/services/tick",
        Some("archive-secret"),
        None,
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["running"], false);

    let (status, body) = request(
        server.addr,
        "POST",
        "/v1/services/tick/start",
        Some("archive-secret"),
        None,
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["running"], true);

    let (status, body) = request(
        server.addr,
        "GET",
        "/v1/services/tick",
        Some("archive-secret"),
        None,
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["running"], true);
    assert_eq!(body["symbols"], 1);

    let (status, body) = request(
        server.addr,
        "POST",
        "/v1/services/tick/stop",
        Some("archive-secret"),
        None,
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["running"], false);

    let (status, body) = request(
        server.addr,
        "GET",
        "/v1/services/tick",
        Some("archive-secret"),
        None,
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["running"], false);
}
