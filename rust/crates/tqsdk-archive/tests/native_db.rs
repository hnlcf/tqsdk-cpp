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
