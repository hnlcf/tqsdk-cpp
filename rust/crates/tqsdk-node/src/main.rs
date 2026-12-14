use tqsdk_node::{config, runtime};

use std::path::PathBuf;
use std::process::ExitCode;

use clap::Parser;
use tqsdk_catalog::Catalog;
use tqsdk_serve::{ActorHandle, StatusUpdate};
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

    let mut actors = std::collections::BTreeMap::new();
    let mut ipc_tasks = Vec::new();
    for account in &loaded.accounts {
        let (ipc, ipc_rx) = tqsdk_ipc::channel();
        let mut settings = loaded.serve.clone();
        settings.primary_account = account.id.clone();
        settings.default_account = account.id.clone();
        tracing::info!(account = %account.id, "starting account actor");
        let actor = ActorHandle::spawn(settings, ipc);
        let ipc_actor = actor.clone();
        let ipc_config = account.ipc.clone();
        ipc_tasks.push(tokio::spawn(async move {
            runtime::run_ipc(ipc_config, ipc_actor, ipc_rx).await;
        }));
        actors.insert(account.id.clone(), actor);
    }
    let primary = loaded
        .accounts
        .iter()
        .position(|account| account.id == loaded.primary_account)
        .and_then(|index| actors.get(&loaded.accounts[index].id).cloned())
        .or_else(|| actors.values().next().cloned())
        .expect("at least one configured account");
    let actor = primary.with_accounts(actors);
    let catalog = Catalog::new(loaded.catalog.clone());
    tracing::info!(
        instruments_enabled = loaded.catalog.symbols.enabled,
        continuous_enabled = loaded.catalog.continuous.enabled,
        holidays_enabled = loaded.catalog.holidays.enabled,
        "catalog initialized"
    );
    catalog.start_background_refresh();
    tracing::info!(
        bind = %loaded.serve.bind,
        port = loaded.serve.port,
        accounts = loaded.serve.account_ids.len(),
        "starting HTTP/WS server"
    );
    let server_actor = actor.clone();
    let server_catalog = catalog.clone();
    let mut server_task =
        tokio::spawn(
            async move { tqsdk_serve::serve_with_catalog(server_actor, server_catalog).await },
        );

    tokio::select! {
        _ = tokio::signal::ctrl_c() => {
            tracing::info!("shutdown signal received");
        }
        result = &mut server_task => {
            match result {
                Ok(Ok(())) => tracing::warn!("http server stopped unexpectedly"),
                Ok(Err(error)) => tracing::error!(%error, "http server error"),
                Err(error) => tracing::error!(%error, "http server task failed"),
            }
        }
    }

    tracing::info!("shutting down node");
    actor.status(StatusUpdate::Closed).await.ok();
    server_task.abort();
    for task in ipc_tasks {
        task.abort();
    }
    ExitCode::SUCCESS
}
