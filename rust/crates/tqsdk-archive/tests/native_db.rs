use serde_json::json;
use tqsdk_archive::db::ArchiveDb;

fn temp_db() -> (std::path::PathBuf, ArchiveDb) {
    let path = std::env::temp_dir().join(format!(
        "tqsdk-archive-native-{}-{}.duckdb",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .expect("clock")
            .as_nanos()
    ));
    let db = ArchiveDb::new(&path, None);
    db.initialize().expect("duckdb initialize");
    (path, db)
}

#[test]
fn native_archive_query_roundtrip() {
    let (path, db) = temp_db();
    let inserted = db
        .bars_upsert_json(
            &[
                json!({"symbol":"SHFE.rb2701","duration_ns":60_000_000_000i64,"bar":{
                    "datetime":100i64,"open":10.0,"high":12.0,"low":9.0,"close":11.0,
                    "volume":5,"open_oi":7,"close_oi":8
                }}),
                json!({"symbol":"SHFE.rb2701","duration_ns":60_000_000_000i64,"bar":{
                    "datetime":200i64,"open":11.0,"high":13.0,"low":10.0,"close":12.0,
                    "volume":6,"open_oi":8,"close_oi":9
                }}),
            ],
            "test",
        )
        .expect("insert bars");
    assert_eq!(inserted, 2);

    let (bars, has_more) = db
        .page_before("SHFE.rb2701", 60_000_000_000, 300, 10)
        .expect("page before");
    assert!(!has_more);
    assert_eq!(bars.len(), 2);
    assert_eq!(bars[0]["datetime"], 100);
    assert_eq!(bars[1]["close"], 12.0);
    assert_eq!(bars[0]["volume"], 5);

    let coverage = db
        .coverage("SHFE.rb2701", 60_000_000_000)
        .expect("coverage");
    assert_eq!(coverage["status"], "missing");

    std::fs::remove_file(path).ok();
}

#[test]
fn native_archive_tick_parquet_roundtrip() {
    let (path, db) = temp_db();
    let ticks_dir = std::env::temp_dir().join(format!(
        "tqsdk-archive-ticks-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .expect("clock")
            .as_nanos()
    ));
    let (accepted, files) = db
        .write_ticks_json(
            &ticks_dir,
            &[json!({
                "instrument_id": "SHFE.rb2701",
                "datetime": "2026-12-13 10:00:00.000000",
                "last_price": 3800.0,
                "volume": 42,
                "bid_price": [3799.0, null, null, null, null],
                "ask_price": [3801.0, null, null, null, null],
                "bid_volume": [1, 0, 0, 0, 0],
                "ask_volume": [2, 0, 0, 0, 0]
            })],
        )
        .expect("write ticks");
    assert_eq!((accepted, files), (1, 1));
    let ticks = db
        .read_ticks(&ticks_dir, "SHFE.rb2701", 10)
        .expect("read ticks");
    assert_eq!(ticks.len(), 1);
    assert_eq!(ticks[0]["last_price"], 3800.0);
    assert_eq!(ticks[0]["bid_price"][0], 3799.0);
    std::fs::remove_dir_all(ticks_dir).ok();
    std::fs::remove_file(path).ok();
}

#[test]
fn native_archive_compacts_tick_partitions() {
    let (path, db) = temp_db();
    let ticks_dir = std::env::temp_dir().join(format!(
        "tqsdk-archive-compact-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .expect("clock")
            .as_nanos()
    ));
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
    db.write_ticks_json(&ticks_dir, std::slice::from_ref(&tick))
        .expect("first tick file");
    std::thread::sleep(std::time::Duration::from_millis(2));
    db.write_ticks_json(&ticks_dir, &[tick])
        .expect("second tick file");
    let (partitions, removed) = db.compact_ticks(&ticks_dir).expect("compact");
    assert_eq!(partitions, 1);
    assert_eq!(removed, 2);
    let ticks = db
        .read_ticks(&ticks_dir, "SHFE.rb2701", 10)
        .expect("read compacted");
    assert_eq!(ticks.len(), 2);
    std::fs::remove_dir_all(ticks_dir).ok();
    std::fs::remove_file(path).ok();
}

#[test]
fn native_archive_large_batch_write_roundtrip() {
    let (path, db) = temp_db();
    let rows: Vec<serde_json::Value> = (0..10_000i64)
        .map(|index| {
            json!({
                "symbol": "SHFE.rb2701",
                "duration_ns": 60_000_000_000i64,
                "bar": {
                    "datetime": index + 1,
                    "open": 10.0 + index as f64,
                    "high": 12.0 + index as f64,
                    "low": 9.0 + index as f64,
                    "close": 11.0 + index as f64,
                    "volume": index as u64,
                    "open_oi": index as u64,
                    "close_oi": index as u64
                }
            })
        })
        .collect();
    let inserted = db
        .bars_upsert_json(&rows, "test")
        .expect("insert large batch");
    assert_eq!(inserted, 10_000);

    let bars = db
        .page_range("SHFE.rb2701", 60_000_000_000, 0, i64::MAX, 20_000)
        .expect("page large batch");
    assert_eq!(bars.len(), 10_000);
    assert_eq!(
        bars.first().and_then(|bar| bar["datetime"].as_i64()),
        Some(1)
    );
    assert_eq!(
        bars.last().and_then(|bar| bar["datetime"].as_i64()),
        Some(10_000)
    );
    let recent = db
        .bars_from("SHFE.rb2701", 60_000_000_000, 9_990)
        .expect("bars from");
    assert_eq!(recent.len(), 11);
    assert_eq!(recent[0]["datetime"], 9_990);
    assert_eq!(recent[10]["datetime"], 10_000);

    std::fs::remove_file(path).ok();
}

#[test]
fn native_archive_upserts_dedupes_bars_and_series_state() {
    let (path, db) = temp_db();
    let bar = |close: f64| {
        json!({"symbol":"SHFE.rb2701","duration_ns":60_000_000_000i64,"bar":{
            "datetime":100i64,"open":10.0,"high":12.0,"low":9.0,"close":close,
            "volume":5,"open_oi":7,"close_oi":8
        }})
    };
    db.bars_upsert_json(&[bar(11.0), bar(11.5)], "test")
        .expect("insert duplicate batch");
    db.bars_upsert_json(&[bar(12.5)], "test")
        .expect("upsert overwrite");
    let bars = db
        .page_range("SHFE.rb2701", 60_000_000_000, 0, i64::MAX, 100)
        .expect("bars");
    assert_eq!(bars.len(), 1);
    assert_eq!(bars[0]["close"], 12.5);
    assert_eq!(
        db.bar_bounds("SHFE.rb2701", 60_000_000_000)
            .expect("bounds"),
        (100, 100)
    );
    db.upsert_series_state(&tqsdk_archive::db::SeriesState {
        symbol: "SHFE.rb2701",
        duration_ns: 60_000_000_000,
        earliest_ns: 100,
        latest_ns: 100,
        complete_before_ns: 100,
        history_complete: false,
        status: "running",
        last_error: "",
    })
    .expect("state one");
    db.upsert_series_state(&tqsdk_archive::db::SeriesState {
        symbol: "SHFE.rb2701",
        duration_ns: 60_000_000_000,
        earliest_ns: 100,
        latest_ns: 100,
        complete_before_ns: 100,
        history_complete: true,
        status: "ok",
        last_error: "",
    })
    .expect("state two");
    let state = db
        .series_state("SHFE.rb2701", 60_000_000_000)
        .expect("state")
        .expect("present");
    assert!(state.history_complete);
    assert_eq!(state.status, "ok");
    let status = db.status("1GB", "tmp", "1GB");
    assert_eq!(status["schema_version"], "3");
    assert_eq!(status["kline_rows"], 1);
    assert_eq!(status["kline_series"], 1);
    std::fs::remove_file(path).ok();
}

#[test]
fn native_archive_continuous_symbol_partitions_by_underlying_exchange() {
    let (path, db) = temp_db();
    let ticks_dir = std::env::temp_dir().join(format!(
        "tqsdk-archive-continuous-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .expect("clock")
            .as_nanos()
    ));
    let tick = json!({
        "instrument_id": "KQ.i@SHFE.rb2701",
        "datetime": "2026-12-13 10:00:00.000000",
        "last_price": 3800.0,
        "volume": 42,
        "bid_price": [3799.0, null, null, null, null],
        "ask_price": [3801.0, null, null, null, null],
        "bid_volume": [1, 0, 0, 0, 0],
        "ask_volume": [2, 0, 0, 0, 0]
    });
    db.write_ticks_json(&ticks_dir, &[tick])
        .expect("write continuous tick");
    assert!(ticks_dir.join("exchange=SHFE").is_dir());
    let ticks = db
        .read_ticks(&ticks_dir, "KQ.i@SHFE.rb2701", 10)
        .expect("read continuous tick");
    assert_eq!(ticks.len(), 1);
    assert_eq!(ticks[0]["instrument_id"], "KQ.i@SHFE.rb2701");
    std::fs::remove_dir_all(ticks_dir).ok();
    std::fs::remove_file(path).ok();
}
