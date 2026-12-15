use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::{Duration, Instant};

use clap::{Args, Parser, Subcommand};
use serde_json::json;
use tqsdk_archive::db::ArchiveDb;
use tqsdk_archive::{ArchiveFile, Client, period_duration};

#[derive(Parser)]
#[command(
    name = "tqsdk-archive-cli",
    about = "Control and query the tqsdk archive daemon"
)]
struct Cli {
    #[arg(short, long, default_value = "config/archive.toml")]
    config: String,
    #[command(subcommand)]
    command: Commands,
}

#[derive(Subcommand)]
enum Commands {
    Start {
        #[arg(long, default_value_t = 15)]
        wait_seconds: u64,
    },
    Stop {
        #[arg(long, default_value_t = 60)]
        wait_seconds: u64,
    },
    Status,
    Metrics,
    Backup {
        /// Keep this many most recent backups (0 = do not prune).
        #[arg(long)]
        keep: Option<usize>,
    },
    /// Offline restore of a DuckDB export directory into a database file.
    /// Stop tqsdk-archived before restoring a live database.
    Restore {
        backup: String,
        /// Target database path (defaults to archive.db from the config).
        #[arg(long)]
        db: Option<String>,
        /// Replace an existing target; the old DB is kept beside it.
        #[arg(long)]
        force: bool,
    },
    Coverage {
        #[arg(long)]
        symbol: String,
        #[arg(long)]
        period: String,
    },
    Ticks {
        #[arg(long)]
        symbol: String,
        #[arg(long, default_value_t = 1000)]
        limit: u32,
    },
    Query {
        #[arg(long)]
        symbol: String,
        #[arg(long)]
        period: String,
        #[arg(long, default_value_t = 0)]
        before_ns: i64,
        #[arg(long, default_value_t = 1000)]
        limit: u32,
    },
    Job {
        #[command(subcommand)]
        command: JobCommand,
    },
    Backfill(JobArgs),
    Update(JobArgs),
    Derive(JobArgs),
    Compact,
    Import {
        #[arg(long)]
        symbol: String,
        #[arg(long)]
        period: String,
        #[arg(long)]
        file: String,
        #[arg(long, default_value = "imported")]
        source: String,
    },
    Tick {
        #[command(subcommand)]
        command: TickCommand,
    },
}

#[derive(Subcommand)]
enum JobCommand {
    Submit { kind: String },
    List,
    Get { id: String },
    Cancel { id: String },
}

#[derive(Args, Default)]
struct JobArgs {
    #[arg(long)]
    all: bool,
    #[arg(long)]
    priority: bool,
    #[arg(long)]
    symbol: Vec<String>,
    #[arg(long)]
    period: Option<String>,
    #[arg(long)]
    skip_period: Vec<String>,
    #[arg(long, default_value_t = 1)]
    workers: u32,
    #[arg(long, default_value_t = 0)]
    max_symbols: u32,
    #[arg(long)]
    refresh: bool,
    #[arg(long, default_value_t = 0)]
    max_pages: u32,
    #[arg(long)]
    resume: bool,
}

#[derive(Subcommand)]
enum TickCommand {
    Start,
    Stop,
    Status,
}

fn main() {
    let cli = Cli::parse();
    if let Err(error) = run(&cli) {
        eprintln!("tqsdk-archive-cli: {error}");
        std::process::exit(1);
    }
}

fn run(cli: &Cli) -> Result<(), String> {
    let config = tqsdk_archive::load(&cli.config).map_err(|error| error.to_string())?;
    let client = Client::new(&config);
    match &cli.command {
        Commands::Start { wait_seconds } => start(&config, &client, &cli.config, *wait_seconds),
        Commands::Stop { wait_seconds } => stop(&config, *wait_seconds),
        Commands::Status => client
            .print("GET", "/v1/status", None)
            .map_err(|e| e.to_string()),
        Commands::Coverage { symbol, period } => {
            let duration = period_duration(period);
            if duration == 0 {
                return Err(format!("unknown period {period}"));
            }
            client
                .print(
                    "GET",
                    &format!("/v1/coverage?symbol={symbol}&duration_ns={duration}"),
                    None,
                )
                .map_err(|e| e.to_string())
        }
        Commands::Ticks { symbol, limit } => client
            .print(
                "GET",
                &format!("/v1/ticks?symbol={symbol}&limit={limit}"),
                None,
            )
            .map_err(|e| e.to_string()),
        Commands::Query {
            symbol,
            period,
            before_ns,
            limit,
        } => {
            let duration = period_duration(period);
            if duration == 0 {
                return Err(format!("unknown period {period}"));
            }
            let mut target =
                format!("/v1/klines?symbol={symbol}&duration_ns={duration}&limit={limit}");
            if *before_ns > 0 {
                target.push_str(&format!("&before_ns={before_ns}"));
            }
            client
                .print("GET", &target, None)
                .map_err(|e| e.to_string())
        }
        Commands::Job { command } => {
            let (method, target, body) = match command {
                JobCommand::Submit { kind } => (
                    "POST",
                    "/v1/jobs".to_string(),
                    Some(json!({"kind": kind, "params": {}}).to_string()),
                ),
                JobCommand::List => ("GET", "/v1/jobs".to_string(), None),
                JobCommand::Get { id } => ("GET", format!("/v1/jobs/{id}"), None),
                JobCommand::Cancel { id } => ("POST", format!("/v1/jobs/{id}/cancel"), None),
            };
            client
                .print(method, &target, body.as_deref())
                .map_err(|e| e.to_string())
        }
        Commands::Metrics => client
            .print("GET", "/metrics", None)
            .map_err(|e| e.to_string()),
        Commands::Backup { keep } => {
            let target = match keep {
                Some(value) => format!("/v1/backup?keep={value}"),
                None => "/v1/backup".to_string(),
            };
            client
                .print("POST", &target, None)
                .map_err(|e| e.to_string())
        }
        Commands::Restore { backup, db, force } => {
            let target = match db {
                Some(path) if !path.trim().is_empty() => PathBuf::from(path.trim()),
                _ => config.archive.db.clone(),
            };
            if target.as_os_str().is_empty() {
                return Err(
                    "no restore database path: pass --db or set archive.db in config".to_string(),
                );
            }
            let value = ArchiveDb::restore_database(Path::new(backup), &target, *force, None)?;
            println!(
                "{}",
                serde_json::to_string_pretty(&value).map_err(|e| e.to_string())?
            );
            Ok(())
        }
        Commands::Backfill(args) => submit_job(&client, "backfill", args),
        Commands::Update(args) => submit_job(&client, "update", args),
        Commands::Derive(args) => submit_job(&client, "derive", args),
        Commands::Compact => client
            .print(
                "POST",
                "/v1/jobs",
                Some(&json!({"kind": "compact_ticks", "priority": 0}).to_string()),
            )
            .map_err(|e| e.to_string()),
        Commands::Import {
            symbol,
            period,
            file,
            source,
        } => client
            .print(
                "POST",
                "/v1/jobs",
                Some(
                    &json!({"kind": "import", "params": {
                        "symbol": symbol, "period": period, "file": file, "source": source
                    }})
                    .to_string(),
                ),
            )
            .map_err(|e| e.to_string()),
        Commands::Tick { command } => {
            let (method, target) = match command {
                TickCommand::Start => ("POST", "/v1/services/tick/start"),
                TickCommand::Stop => ("POST", "/v1/services/tick/stop"),
                TickCommand::Status => ("GET", "/v1/services/tick"),
            };
            client
                .print(method, target, None)
                .map_err(|e| e.to_string())
        }
    }
}

fn submit_job(client: &Client, kind: &str, args: &JobArgs) -> Result<(), String> {
    let mut params = json!({
        "all": args.all,
        "priority": args.priority,
        "symbol": args.symbol,
        "workers": args.workers,
        "max_symbols": args.max_symbols,
        "refresh": args.refresh,
        "max_pages": args.max_pages,
        "resume": args.resume,
    });
    if let Some(period) = &args.period {
        params["period"] = json!(period);
    }
    if !args.skip_period.is_empty() {
        params["skip_periods"] = json!(args.skip_period);
    }
    client
        .print(
            "POST",
            "/v1/jobs",
            Some(&json!({"kind": kind, "params": params}).to_string()),
        )
        .map_err(|error| error.to_string())
}

fn start(
    config: &ArchiveFile,
    client: &Client,
    config_path: &str,
    wait_seconds: u64,
) -> Result<(), String> {
    if client.health() {
        println!("tqsdk-archived already running");
        return Ok(());
    }
    let pid_file = &config.archive.control.pid_file;
    if let Some(pid) = read_pid(pid_file)
        && pid_alive(pid)
    {
        println!("tqsdk-archived already running pid={pid}");
        return Ok(());
    }
    if let Some(parent) = pid_file.parent() {
        std::fs::create_dir_all(parent).map_err(|error| error.to_string())?;
    }
    let binary = std::env::var("TQSDK_ARCHIVED_BIN").unwrap_or_else(|_| "tqsdk-archived".into());
    let log_path = pid_file
        .parent()
        .unwrap_or_else(|| Path::new("."))
        .join("archived.log");
    let log = std::fs::OpenOptions::new()
        .create(true)
        .append(true)
        .open(&log_path)
        .map_err(|error| error.to_string())?;
    let child = Command::new(&binary)
        .arg("-c")
        .arg(config_path)
        .stdout(log.try_clone().map_err(|error| error.to_string())?)
        .stderr(log)
        .spawn()
        .map_err(|error| format!("start {binary}: {error}"))?;
    let pid = child.id();
    std::fs::write(pid_file, format!("{pid}\n")).map_err(|error| error.to_string())?;
    let deadline = Instant::now() + Duration::from_secs(wait_seconds.max(1));
    while Instant::now() < deadline {
        if client.health() {
            println!("tqsdk-archived started pid={pid}");
            return Ok(());
        }
        if !pid_alive(pid) {
            break;
        }
        std::thread::sleep(Duration::from_millis(100));
    }
    Err(format!(
        "tqsdk-archived did not become ready; see {}",
        log_path.display()
    ))
}

fn stop(config: &ArchiveFile, wait_seconds: u64) -> Result<(), String> {
    let pid_file = &config.archive.control.pid_file;
    let Some(pid) = read_pid(pid_file) else {
        println!("tqsdk-archived is not running");
        return Ok(());
    };
    if !pid_alive(pid) {
        let _ = std::fs::remove_file(pid_file);
        println!("tqsdk-archived is not running");
        return Ok(());
    }
    let status = Command::new("kill")
        .arg("-TERM")
        .arg(pid.to_string())
        .status()
        .map_err(|error| error.to_string())?;
    if !status.success() {
        return Err(format!("failed to signal pid={pid}"));
    }
    let deadline = Instant::now() + Duration::from_secs(wait_seconds.max(1));
    while Instant::now() < deadline {
        if !pid_alive(pid) {
            let _ = std::fs::remove_file(pid_file);
            println!("tqsdk-archived stopped pid={pid}");
            return Ok(());
        }
        std::thread::sleep(Duration::from_millis(100));
    }
    Err(format!("pid={pid} is still running after SIGTERM"))
}

fn read_pid(path: &Path) -> Option<u32> {
    std::fs::read_to_string(path).ok()?.trim().parse().ok()
}

fn pid_alive(pid: u32) -> bool {
    Path::new(&format!("/proc/{pid}")).exists()
}
