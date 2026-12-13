mod config;
mod ctp;
mod ctp_ffi;
mod hub;
mod md;
mod server;
mod td;
mod tq_protocol;
mod tq_td;
mod tq_ws;

use std::path::PathBuf;
use std::process::ExitCode;

use clap::Parser;
use tracing_subscriber::EnvFilter;

#[derive(Debug, Parser)]
#[command(
    name = "tqsdk-gw-rs",
    version,
    about = "Rust gateway process for TQSDK"
)]
struct Cli {
    #[arg(short = 'c', long, value_name = "PATH", default_value = "config")]
    config: PathBuf,
    #[arg(long)]
    check_config: bool,
    #[arg(
        short = 'l',
        long,
        default_value = "info,tqsdk_gateway=debug,tqsdk_ipc=debug",
        value_name = "FILTER"
    )]
    log_level: String,
}

fn main() -> ExitCode {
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
    tracing::info!(config = %loaded.summary(), "rust gateway");
    if cli.check_config {
        println!("configuration OK: {}", loaded.summary());
        return ExitCode::SUCCESS;
    }

    let threads = loaded.threads;
    let runtime = match tokio::runtime::Builder::new_multi_thread()
        .worker_threads(threads)
        .enable_all()
        .build()
    {
        Ok(runtime) => runtime,
        Err(error) => {
            tracing::error!(%error, "runtime init failed");
            return ExitCode::FAILURE;
        }
    };
    match runtime.block_on(server::run(loaded)) {
        Ok(()) => ExitCode::SUCCESS,
        Err(error) => {
            tracing::error!(%error, "gateway stopped");
            ExitCode::FAILURE
        }
    }
}
