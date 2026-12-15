use std::net::SocketAddr;
use std::path::PathBuf;
use std::time::{SystemTime, UNIX_EPOCH};

use serde_json::{Value, json};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tqsdk_archive::db::ArchiveDb;
use tqsdk_archive::http::router;
use tqsdk_archive::{ArchiveFile, ArchiveSection};

async fn raw_request(
    addr: SocketAddr,
    method: &str,
    path: &str,
    token: Option<&str>,
) -> (u16, String) {
    let mut stream = TcpStream::connect(addr).await.expect("connect");
    let mut head = format!("{method} {path} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n");
    if let Some(token) = token {
        head.push_str(&format!("Authorization: Bearer {token}\r\n"));
    }
    if method == "POST" {
        head.push_str("Content-Length: 0\r\n");
    }
    head.push_str("\r\n");
    stream.write_all(head.as_bytes()).await.expect("write");
    let mut response = Vec::new();
    stream.read_to_end(&mut response).await.expect("read");
    let text = String::from_utf8_lossy(&response).to_string();
    let (headers, body) = text.split_once("\r\n\r\n").unwrap_or(("", ""));
    let status = headers
        .split_whitespace()
        .nth(1)
        .and_then(|value| value.parse().ok())
        .unwrap_or(0);
    (status, body.to_string())
}

#[tokio::test]
async fn archive_metrics_and_backup_export_work() {
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .expect("clock")
        .as_nanos();
    let root =
        std::env::temp_dir().join(format!("tqsdk-archive-ops-{}-{stamp}", std::process::id()));
    std::fs::create_dir_all(&root).expect("temp");
    let db_path = root.join("archive.duckdb");
    let db = ArchiveDb::new(db_path.clone(), None);
    db.initialize().expect("initialize");
    db.bars_upsert_json(
        &[json!({
            "symbol": "SHFE.rb2701",
            "duration_ns": 60_000_000_000i64,
            "bar": {"datetime":100i64,"open":10.0,"high":12.0,"low":9.0,"close":11.0,
                    "volume":5,"open_oi":7,"close_oi":8}
        })],
        "test",
    )
    .expect("bars");
    let mut archive = ArchiveSection {
        token: "secret".to_string(),
        db: db_path,
        jobs_file: root.join("jobs.json"),
        ticks_dir: root.join("ticks"),
        backup_dir: root.join("backups"),
        tick: tqsdk_archive::TickSection {
            enabled: false,
            ..Default::default()
        },
        ..ArchiveSection::default()
    };
    archive.tick.enabled = false;
    let config = ArchiveFile { archive };
    let app = router(db.clone(), config);
    let listener = TcpListener::bind("127.0.0.1:0").await.expect("bind");
    let addr = listener.local_addr().expect("addr");
    let task = tokio::spawn(async move {
        axum::serve(listener, app).await.expect("serve");
    });

    let (status, _body) = raw_request(addr, "GET", "/metrics", None).await;
    assert_eq!(status, 401);
    let (status, body) = raw_request(addr, "GET", "/metrics", Some("secret")).await;
    assert_eq!(status, 200, "{body}");
    assert!(body.contains("tqsdk_archive_up 1"));
    assert!(body.contains("tqsdk_archive_schema_version 3"));
    assert!(body.contains("tqsdk_archive_kline_rows 1"));
    assert!(body.contains("tqsdk_archive_tick_running 0"));
    assert!(body.contains("tqsdk_archive_jobs{state=\"queued\"}"));

    let (status, body) = raw_request(addr, "POST", "/v1/backup", Some("secret")).await;
    assert_eq!(status, 200, "{body}");
    let value: Value = serde_json::from_str(&body).expect("backup json");
    assert_eq!(value["ok"], true);
    let path = PathBuf::from(value["path"].as_str().expect("path"));
    assert!(path.is_dir(), "backup dir missing: {}", path.display());
    assert!(
        path.join("schema.sql").is_file(),
        "exported schema.sql missing in {}",
        path.display()
    );
    assert!(value["files"].as_u64().unwrap_or(0) >= 1);
    assert!(value["bytes"].as_u64().unwrap_or(0) > 0);

    // Retention: create two older backups and verify keep=1 removes both.
    let backups = root.join("backups");
    for old in ["backup_1", "backup_2"] {
        let dir = backups.join(old);
        std::fs::create_dir_all(&dir).expect("old backup dir");
        std::fs::write(dir.join("dummy.parquet"), b"old").expect("old file");
    }
    let (status, body) = raw_request(addr, "POST", "/v1/backup?keep=1", Some("secret")).await;
    assert_eq!(status, 200, "{body}");
    let second: Value = serde_json::from_str(&body).expect("second backup json");
    assert_eq!(second["pruned"], 3, "{second}");
    assert!(!backups.join("backup_1").exists());
    assert!(!backups.join("backup_2").exists());
    let latest = PathBuf::from(second["path"].as_str().expect("path"));
    assert!(latest.is_dir());

    // Restore into a new database and verify data + force behavior.
    let restored = root.join("restored.duckdb");
    let restore =
        ArchiveDb::restore_database(&latest, &restored, false, None).expect("restore backup");
    assert_eq!(restore["ok"], true, "{restore}");
    assert_eq!(restore["kline_rows"], 1, "{restore}");
    let restored_db = ArchiveDb::new(restored.clone(), None);
    let count = restored_db
        .query_json("SELECT count(*) AS n FROM kline_bars")
        .expect("restored count");
    assert_eq!(count[0]["n"], 1);
    let again = ArchiveDb::restore_database(&latest, &restored, false, None)
        .expect_err("existing target must require force");
    assert!(again.contains("already exists"), "{again}");
    let forced =
        ArchiveDb::restore_database(&latest, &restored, true, None).expect("forced restore");
    assert!(forced["previous_db"].as_str().is_some(), "{forced}");

    task.abort();
    let _ = task.await;
    let _ = std::fs::remove_dir_all(&root);
}
