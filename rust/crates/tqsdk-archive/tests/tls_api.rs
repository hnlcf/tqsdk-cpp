#![cfg(unix)]

use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use tokio::net::TcpListener;
use tqsdk_archive::db::ArchiveDb;
use tqsdk_archive::http;
use tqsdk_archive::{ArchiveFile, ArchiveSection, HttpTlsSection};
use tqsdk_ipc::TlsOptions;

fn temp_root() -> PathBuf {
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .expect("clock")
        .as_nanos();
    let root =
        std::env::temp_dir().join(format!("tqsdk-archive-tls-{}-{stamp}", std::process::id()));
    std::fs::create_dir_all(&root).expect("temp");
    root
}

fn fixture(name: &str) -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../tqsdk-ipc/tests/fixtures/tls")
        .join(name)
}

#[test]
fn archive_tls_validation_and_base_url() {
    let root = temp_root();
    let mut config = ArchiveFile {
        archive: ArchiveSection {
            bind: "0.0.0.0".to_string(),
            db: root.join("archive.duckdb"),
            ticks_dir: root.join("ticks"),
            http: tqsdk_archive::HttpSection {
                bind: "0.0.0.0".to_string(),
                port: 18443,
                token: "token".to_string(),
                tls: None,
            },
            ..ArchiveSection::default()
        },
    };
    assert!(
        config.validate_for_daemon().is_err(),
        "non-loopback archive must require TLS"
    );
    config.archive.http.tls = Some(HttpTlsSection {
        enabled: true,
        ca_file: fixture("ca.pem").display().to_string(),
        cert_file: fixture("server.pem").display().to_string(),
        key_file: fixture("server.key").display().to_string(),
        server_name: "localhost".to_string(),
        verify_peer: true,
        require_client_cert: true,
    });
    config.validate_for_daemon().expect("TLS config valid");
    assert!(config.base_url().starts_with("https://"));

    config.archive.http.tls = Some(HttpTlsSection {
        enabled: true,
        cert_file: String::new(),
        ..HttpTlsSection::default()
    });
    assert!(config.validate().is_err());
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn archive_https_requires_client_certificate_and_token() {
    let root = temp_root();
    let mut config = ArchiveFile::default();
    config.archive.db = root.join("archive.duckdb");
    config.archive.jobs_file = root.join("jobs.json");
    config.archive.ticks_dir = root.join("ticks");
    config.archive.tick.enabled = false;
    config.archive.http.bind = "127.0.0.1".to_string();
    config.archive.http.port = 18443;
    config.archive.http.token = "archive-secret".to_string();
    config.archive.http.tls = Some(HttpTlsSection {
        enabled: true,
        ca_file: fixture("ca.pem").display().to_string(),
        cert_file: fixture("server.pem").display().to_string(),
        key_file: fixture("server.key").display().to_string(),
        server_name: "localhost".to_string(),
        verify_peer: true,
        require_client_cert: true,
    });
    let db = ArchiveDb::new(config.archive.db.clone(), None);
    db.initialize().expect("db");
    let (router, tick_service) = http::router_with_service(db, config.clone());
    let listener = TcpListener::bind("127.0.0.1:0").await.expect("bind");
    let addr = listener.local_addr().expect("addr");
    let tls = http::tls_options(config.archive.http.tls.as_ref().expect("tls")).expect("tls");
    let acceptor =
        tokio_rustls::TlsAcceptor::from(Arc::new(tls.server_config().expect("server config")));
    let tls_listener = http::TlsListener::new(listener, acceptor, addr);
    let server = tokio::spawn(async move {
        axum::serve(tls_listener, router)
            .with_graceful_shutdown(std::future::pending::<()>())
            .await
    });

    tokio::time::sleep(Duration::from_millis(50)).await;
    let client_tls = TlsOptions {
        ca_file: fixture("ca.pem"),
        cert_file: fixture("client.pem"),
        key_file: fixture("client.key"),
        server_name: "localhost".to_string(),
        verify_peer: true,
        require_client_cert: false,
    };
    let agent = ureq::AgentBuilder::new()
        .tls_config(Arc::new(client_tls.client_config().expect("client config")))
        .timeout_connect(Duration::from_secs(2))
        .timeout_read(Duration::from_secs(5))
        .build();
    let url = format!("https://localhost:{}/healthz", addr.port());
    let response = agent.get(&url).call().expect("https healthz");
    assert_eq!(response.status(), 200);
    let status_url = format!("https://localhost:{}/v1/status", addr.port());
    let unauthorized = agent.get(&status_url).call();
    assert!(matches!(unauthorized, Err(ureq::Error::Status(401, _))));
    let authorized = agent
        .get(&status_url)
        .set("Authorization", "Bearer archive-secret")
        .call()
        .expect("authorized status");
    assert_eq!(authorized.status(), 200);

    let no_identity = TlsOptions {
        ca_file: fixture("ca.pem"),
        cert_file: PathBuf::new(),
        key_file: PathBuf::new(),
        server_name: "localhost".to_string(),
        verify_peer: true,
        require_client_cert: false,
    };
    let anonymous = ureq::AgentBuilder::new()
        .tls_config(Arc::new(no_identity.client_config().expect("config")))
        .timeout_connect(Duration::from_secs(2))
        .timeout_read(Duration::from_secs(2))
        .build();
    let result = anonymous.get(&url).call();
    assert!(result.is_err(), "missing client certificate must fail");

    server.abort();
    tick_service.stop().await;
}
