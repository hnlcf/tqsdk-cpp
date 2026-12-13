mod config;
mod runtime;

use std::path::PathBuf;
use std::process::ExitCode;

use clap::Parser;
use tokio::sync::mpsc;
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
    #[arg(short = 'l', long, default_value = "info", value_name = "FILTER")]
    log_level: String,
}

#[tokio::main]
async fn main() -> ExitCode {
    let cli = Cli::parse();
    let filter =
        EnvFilter::try_from_default_env().unwrap_or_else(|_| EnvFilter::new(cli.log_level.clone()));
    tracing_subscriber::fmt()
        .with_env_filter(filter)
        .with_target(false)
        .init();

    let loaded = match config::load(&cli.config) {
        Ok(loaded) => loaded,
        Err(error) => {
            tracing::error!(%error, path = %cli.config.display(), "configuration error");
            return ExitCode::from(2);
        }
    };
    tracing::info!(config = %loaded.summary(), "phase 1 read-only node");
    if cli.check_config {
        println!("configuration OK: {}", loaded.summary());
        return ExitCode::SUCCESS;
    }

    let (upstream_tx, upstream_rx) = mpsc::unbounded_channel();
    let actor = ActorHandle::spawn(loaded.serve.clone(), upstream_tx);
    let ipc_actor = actor.clone();
    let ipc_config = loaded.ipc.clone();
    let ipc_task = tokio::spawn(async move {
        runtime::run_ipc(ipc_config, ipc_actor, upstream_rx).await;
    });
    let server_actor = actor.clone();
    let mut server_task = tokio::spawn(async move { tqsdk_serve::serve(server_actor).await });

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

    actor.status(StatusUpdate::Closed).await.ok();
    server_task.abort();
    ipc_task.abort();
    ExitCode::SUCCESS
}
