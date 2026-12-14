use tqsdk_node::{admin, config, manager::NodeManager};

use std::path::PathBuf;
use std::process::ExitCode;

use clap::Parser;
use tqsdk_catalog::Catalog;
use tqsdk_node::config::{AdminConfig, LoadedConfig};
use tracing_subscriber::EnvFilter;

#[derive(Debug, Parser)]
#[command(
    name = "tqsdk-node-rs",
    version,
    about = "Phase 1 read-only Rust node for TQSDK"
)]
struct Cli {
    /// Path to node.toml or a directory containing node.toml.
    #[arg(short = 'c', long, value_name = "PATH", default_value = "config")]
    config: PathBuf,

    /// Validate configuration and exit without starting services.
    #[arg(long)]
    check_config: bool,

    /// Log filter when RUST_LOG is not set (for example: info, debug, tqsdk_node=debug).
    #[arg(
        short = 'l',
        long,
        default_value = "info,tqsdk_node=debug,tqsdk_serve=debug,tqsdk_catalog=debug,tqsdk_ipc=debug",
        value_name = "FILTER"
    )]
    log_level: String,
}

#[tokio::main]
async fn main() -> ExitCode {
    let cli = Cli::parse();
    let filter =
        EnvFilter::try_from_default_env().unwrap_or_else(|_| EnvFilter::new(cli.log_level.clone()));
    tracing_subscriber::fmt()
        .with_env_filter(filter)
        .with_target(true)
        .init();

    let loaded = match config::load(&cli.config) {
        Ok(loaded) => loaded,
        Err(error) => {
            tracing::error!(%error, path = %cli.config.display(), "configuration error");
            return ExitCode::from(2);
        }
    };
    tracing::info!(
        config = %loaded.summary(),
        accounts = loaded.accounts.len(),
        primary = %loaded.primary_account,
        "node configuration loaded"
    );
    tracing::debug!(
        symbols_file = %loaded.catalog.symbols.file.display(),
        continuous_file = %loaded.catalog.continuous.file.display(),
        holiday_file = %loaded.catalog.holidays.file.display(),
        "catalog file configuration"
    );
    if cli.check_config {
        println!("configuration OK: {}", loaded.summary());
        return ExitCode::SUCCESS;
    }

    let admin_config = loaded.admin.clone();
    run_managed(loaded, admin_config).await
}

async fn run_managed(loaded: LoadedConfig, admin_config: AdminConfig) -> ExitCode {
    let admin_enabled = loaded.admin.enabled;
    let catalog = Catalog::new(loaded.catalog.clone());
    catalog.start_background_refresh();
    let manager = match NodeManager::start(loaded).await {
        Ok(manager) => manager,
        Err(error) => {
            tracing::error!(%error, "managed node runtime failed to start");
            return ExitCode::FAILURE;
        }
    };
    let actor = manager.router();
    let (shutdown_tx, shutdown_rx) = tokio::sync::watch::channel(false);
    let server_actor = actor.clone();
    let server_catalog = catalog.clone();
    let mut server_shutdown = shutdown_rx.clone();
    let mut server_task = tokio::spawn(async move {
        tqsdk_serve::serve_with_catalog_shutdown(server_actor, server_catalog, async move {
            let _ = server_shutdown.changed().await;
        })
        .await
        .map_err(|error| error.to_string())
    });
    let manager_for_admin = manager.clone();
    let admin_catalog = catalog.clone();
    let mut admin_shutdown = shutdown_rx;
    let mut admin_task = if admin_enabled {
        Some(tokio::spawn(async move {
            admin::serve_admin(
                manager_for_admin,
                admin_catalog,
                &admin_config,
                async move {
                    let _ = admin_shutdown.changed().await;
                },
            )
            .await
        }))
    } else {
        None
    };

    let mut signal = Box::pin(shutdown_signal());
    let server_joined = tokio::select! {
        _ = &mut signal => {
            tracing::info!("shutdown signal received");
            false
        }
        result = &mut server_task => {
            match result {
                Ok(Ok(())) => tracing::warn!("http server stopped unexpectedly"),
                Ok(Err(error)) => tracing::error!(%error, "http server error"),
                Err(error) => tracing::error!(%error, "http server task failed"),
            }
            true
        }
        _ = async {
            match admin_task.as_mut() {
                Some(task) => {
                    let result = (&mut *task).await;
                    match result {
                        Ok(Ok(())) => tracing::warn!("admin server stopped unexpectedly"),
                        Ok(Err(error)) => tracing::error!(%error, "admin server error"),
                        Err(error) => tracing::error!(%error, "admin server task failed"),
                    }
                }
                None => std::future::pending::<()>().await,
            }
        } => false,
    };

    tracing::info!("shutting down managed node");
    let _ = shutdown_tx.send(true);
    if !server_joined
        && tokio::time::timeout(std::time::Duration::from_secs(5), &mut server_task)
            .await
            .is_err()
    {
        server_task.abort();
        let _ = server_task.await;
    }
    if let Some(mut task) = admin_task
        && tokio::time::timeout(std::time::Duration::from_secs(5), &mut task)
            .await
            .is_err()
    {
        task.abort();
        let _ = task.await;
    }
    actor.shutdown_all().await;
    manager.shutdown().await;
    tracing::info!("managed node stopped");
    ExitCode::SUCCESS
}

async fn shutdown_signal() {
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
