use std::path::PathBuf;
use std::process::ExitCode;

use clap::Parser;
use tqsdk_agent::{AgentConfig, AgentRuntime, server};
use tracing_subscriber::EnvFilter;

#[derive(Debug, Parser)]
#[command(
    name = "tqsdk-agent",
    version,
    about = "TQSDK gateway lifecycle agent (local UDS / remote mTLS)"
)]
struct Cli {
    #[arg(short = 'c', long, value_name = "PATH", default_value = "config")]
    config: PathBuf,
    #[arg(long)]
    check_config: bool,
    #[arg(
        short = 'l',
        long,
        default_value = "info,tqsdk_agent=debug,tqsdk_ipc=info",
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

    let config = match AgentConfig::load(&cli.config) {
        Ok(config) => config,
        Err(error) => {
            tracing::error!(%error, path = %cli.config.display(), "agent configuration error");
            return ExitCode::from(2);
        }
    };
    tracing::info!(config = ?config, "agent configuration loaded");
    if cli.check_config {
        println!("configuration OK: agent_id={}", config.id);
        return ExitCode::SUCCESS;
    }

    let runtime = match AgentRuntime::start(config).await {
        Ok(runtime) => runtime,
        Err(error) => {
            tracing::error!(%error, "agent runtime start failed");
            return ExitCode::FAILURE;
        }
    };
    tracing::info!(agent_id = %runtime.config.id, "tqsdk-agent started");
    let (shutdown_tx, shutdown_rx) = tokio::sync::oneshot::channel::<()>();
    let server_runtime = runtime.clone();
    let mut server_task = tokio::spawn(async move {
        server::serve_agent(server_runtime, async move {
            let _ = shutdown_rx.await;
        })
        .await
    });

    let server_done = tokio::select! {
        _ = shutdown_signal() => {
            tracing::info!("agent shutdown signal received");
            false
        }
        result = &mut server_task => {
            match result {
                Ok(Ok(())) => tracing::warn!("agent server stopped unexpectedly"),
                Ok(Err(error)) => tracing::error!(%error, "agent server error"),
                Err(error) => tracing::error!(%error, "agent server task failed"),
            }
            true
        }
    };
    if !server_done {
        let _ = shutdown_tx.send(());
        if tokio::time::timeout(std::time::Duration::from_secs(5), &mut server_task)
            .await
            .is_err()
        {
            server_task.abort();
            let _ = server_task.await;
        }
    }
    runtime.shutdown().await;
    tracing::info!("tqsdk-agent stopped");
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
