use std::net::SocketAddr;

use clap::Parser;
use tqsdk_archive::db::ArchiveDb;
use tqsdk_archive::http;
use tqsdk_archive::{ArchiveFile, load};

#[derive(Parser)]
#[command(name = "tqsdk-archived", about = "Native Rust archive query daemon")]
struct Cli {
    #[arg(short, long, default_value = "config/archive.toml")]
    config: String,
}

#[tokio::main]
async fn main() {
    tracing_subscriber::fmt()
        .with_env_filter(
            tracing_subscriber::EnvFilter::try_from_default_env()
                .unwrap_or_else(|_| "tqsdk_archive=debug,tower_http=info".into()),
        )
        .init();
    let cli = Cli::parse();
    let config = match load(&cli.config) {
        Ok(config) => config,
        Err(error) => {
            eprintln!("tqsdk-archived: {error}");
            std::process::exit(1);
        }
    };
    if let Err(error) = run(config).await {
        eprintln!("tqsdk-archived: {error}");
        std::process::exit(1);
    }
}

async fn run(config: ArchiveFile) -> Result<(), String> {
    config.validate_for_daemon()?;
    let db = ArchiveDb::new(config.archive.db.clone(), None);
    db.initialize()?;
    tracing::info!(
        db = %config.archive.db.display(),
        ticks_dir = %config.archive.ticks_dir.display(),
        "archive database initialized"
    );
    let bind = if config.archive.http.bind.is_empty() {
        &config.archive.bind
    } else {
        &config.archive.http.bind
    };
    let port = if config.archive.http.port == 18093 {
        config.archive.port
    } else {
        config.archive.http.port
    };
    let addr: SocketAddr = format!("{bind}:{port}")
        .parse()
        .map_err(|error| format!("invalid archive bind: {error}"))?;
    tracing::info!(
        %addr,
        token_required = !config.archive.http.token.is_empty(),
        "archive HTTP configured"
    );
    let tls_config = config.archive.http.tls.clone();
    let (router, tick_service) = http::router_with_service(db, config);
    let listener = tokio::net::TcpListener::bind(addr)
        .await
        .map_err(|error| format!("bind {addr}: {error}"))?;
    let result = if let Some(tls) = tls_config
        && tls.enabled
    {
        let options = http::tls_options(&tls)?;
        let server_config = options
            .server_config()
            .map_err(|error| format!("archive TLS config: {error}"))?;
        let acceptor = tokio_rustls::TlsAcceptor::from(std::sync::Arc::new(server_config));
        let tls_listener = http::TlsListener::new(listener, acceptor, addr);
        tracing::info!(
            %addr,
            tls = true,
            require_client_cert = tls.require_client_cert,
            "archive HTTPS listening"
        );
        axum::serve(tls_listener, router)
            .with_graceful_shutdown(shutdown())
            .await
            .map_err(|error| error.to_string())
    } else {
        tracing::info!(%addr, "archive HTTP listening");
        axum::serve(listener, router)
            .with_graceful_shutdown(shutdown())
            .await
            .map_err(|error| error.to_string())
    };
    tick_service.stop().await;
    result
}

async fn shutdown() {
    #[cfg(unix)]
    {
        use tokio::signal::unix::{SignalKind, signal};
        if let Ok(mut terminate) = signal(SignalKind::terminate()) {
            tokio::select! {
                _ = tokio::signal::ctrl_c() => {}
                _ = terminate.recv() => {}
            }
            return;
        }
    }
    let _ = tokio::signal::ctrl_c().await;
}
