use std::io::{Read, Write};
use std::net::TcpListener;
use std::thread;

use tqsdk_catalog::{Catalog, CatalogConfig, SourceConfig};

fn fixture_server() -> String {
    let listener = TcpListener::bind("127.0.0.1:0").expect("listener");
    let addr = listener.local_addr().expect("addr");
    thread::spawn(move || {
        for _ in 0..3 {
            let (mut stream, _) = listener.accept().expect("accept");
            let mut request = [0u8; 2048];
            let size = stream.read(&mut request).expect("read");
            let request = String::from_utf8_lossy(&request[..size]);
            let body = if request.starts_with("GET /symbols ") {
                r#"{"SHFE.rb2701":{"class":"FUTURE","exchange_id":"SHFE"}}"#
            } else if request.starts_with("GET /continuous ") {
                r#"{"SHFE.rb":[["20260101","SHFE.rb2601"]]}"#
            } else {
                r#"["2026-01-01"]"#
            };
            let response = format!(
                "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
                body.len(),
                body
            );
            stream.write_all(response.as_bytes()).expect("write");
        }
    });
    format!("http://{addr}")
}

#[test]
fn downloads_and_persists_catalog_sources() {
    let dir = std::env::temp_dir().join(format!(
        "tqsdk-catalog-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .expect("clock")
            .as_nanos()
    ));
    std::fs::create_dir_all(&dir).expect("temp dir");
    let base = fixture_server();
    let config = CatalogConfig {
        symbols: SourceConfig {
            enabled: true,
            file: dir.join("symbols.json"),
            url: format!("{base}/symbols"),
            refresh_interval: std::time::Duration::from_secs(3600),
            initial_delay: std::time::Duration::ZERO,
        },
        continuous: SourceConfig {
            enabled: true,
            file: dir.join("continuous.json"),
            url: format!("{base}/continuous"),
            refresh_interval: std::time::Duration::from_secs(3600),
            initial_delay: std::time::Duration::ZERO,
        },
        holidays: SourceConfig {
            enabled: true,
            file: dir.join("holidays.json"),
            url: format!("{base}/holidays"),
            refresh_interval: std::time::Duration::from_secs(3600),
            initial_delay: std::time::Duration::ZERO,
        },
    };
    let catalog = Catalog::new(config);
    catalog.refresh_blocking().expect("refresh");
    assert!(catalog.instrument("SHFE.rb2701").is_some());
    assert_eq!(catalog.continuous_table()["SHFE.rb"].len(), 1);
    assert!(catalog.is_holiday("2026-01-01"));
    assert!(dir.join("symbols.json").is_file());
    std::fs::remove_dir_all(dir).ok();
}
