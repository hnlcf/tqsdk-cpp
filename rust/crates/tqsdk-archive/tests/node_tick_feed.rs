use std::time::{Duration, SystemTime, UNIX_EPOCH};

use futures_util::{SinkExt, StreamExt};
use serde_json::json;
use tokio::net::TcpListener;
use tokio_tungstenite::tungstenite::Message;
use tqsdk_archive::db::ArchiveDb;
use tqsdk_archive::tick_service::TickService;
use tqsdk_archive::{ArchiveFile, ArchiveSection, TickSection};

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn archive_tick_collector_consumes_node_shared_md_feed() {
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .expect("clock")
        .as_nanos();
    let root = std::env::temp_dir().join(format!(
        "tqsdk-archive-node-feed-{}-{stamp}",
        std::process::id()
    ));
    std::fs::create_dir_all(&root).expect("temp");
    let listener = TcpListener::bind("127.0.0.1:0").await.expect("bind");
    let addr = listener.local_addr().expect("addr");
    let server = tokio::spawn(async move {
        let Ok((stream, _)) = listener.accept().await else {
            return;
        };
        let Ok(mut ws) = tokio_tungstenite::accept_async(stream).await else {
            return;
        };
        let _ = ws.next().await;
        let snapshot = json!({
            "type": "snapshot",
            "data": {"quotes": {"SHFE.rb2701": {
                "datetime": "2026-12-14 21:00:00",
                "last_price": 3800.0,
                "highest": 3810.0,
                "lowest": 3790.0,
                "open": 3795.0,
                "close": 3800.0,
                "pre_close": 3790.0,
                "pre_settlement": 3790.0,
                "average": 3800.0,
                "turnover": 12345.0,
                "open_interest": 100.0,
                "volume": 42,
                "bid_price1": 3799.0,
                "ask_price1": 3801.0,
            }}}
        });
        let _ = ws.send(Message::Text(snapshot.to_string().into())).await;
        tokio::time::sleep(Duration::from_secs(2)).await;
    });

    let db = ArchiveDb::new(root.join("archive.duckdb"), None);
    db.initialize().expect("db");
    let mut archive = ArchiveSection {
        db: root.join("archive.duckdb"),
        ticks_dir: root.join("ticks"),
        jobs_file: root.join("jobs.json"),
        tick: TickSection {
            enabled: true,
            batch_size: 1,
            flush_interval_ms: 100,
            source: "node".to_string(),
            node_url: format!("ws://127.0.0.1:{}/stream", addr.port()),
            node_account: "default".to_string(),
            node_token: String::new(),
        },
        ..ArchiveSection::default()
    };
    archive.universe.symbols = vec!["SHFE.rb2701".to_string()];
    let config = ArchiveFile { archive };
    let service = TickService::default();
    service
        .start(config, db.clone())
        .expect("start tick service");
    let mut found = false;
    for _ in 0..80 {
        let files = std::fs::read_dir(root.join("ticks"))
            .map(|entries| entries.count())
            .unwrap_or(0);
        if files > 0 {
            found = true;
            break;
        }
        tokio::time::sleep(Duration::from_millis(50)).await;
    }
    service.stop().await;
    server.abort();
    assert!(found, "tick parquet output was not written from node feed");
    let ticks = db
        .read_ticks(&root.join("ticks"), "SHFE.rb2701", 10)
        .expect("read ticks");
    assert!(!ticks.is_empty(), "no ticks readable after node feed");
    let _ = std::fs::remove_dir_all(&root);
}
