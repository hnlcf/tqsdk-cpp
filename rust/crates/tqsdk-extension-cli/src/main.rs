use sha2::{Digest, Sha256};
use std::path::PathBuf;
use std::process::ExitCode;

fn usage() {
    eprintln!("usage:");
    eprintln!("  tqsdk-extension-cli validate <extension-dir>");
    eprintln!("  tqsdk-extension-cli hash <file.wasm>");
}

fn main() -> ExitCode {
    let mut args = std::env::args_os().skip(1);
    let command = args.next().and_then(|v| v.into_string().ok());
    let Some(command) = command else {
        usage();
        return ExitCode::from(2);
    };
    match command.as_str() {
        "hash" => {
            let Some(path) = args.next().map(PathBuf::from) else {
                usage();
                return ExitCode::from(2);
            };
            match std::fs::read(&path) {
                Ok(bytes) => {
                    println!("{}", hex::encode(Sha256::digest(&bytes)));
                    ExitCode::SUCCESS
                }
                Err(error) => {
                    eprintln!("read {}: {error}", path.display());
                    ExitCode::FAILURE
                }
            }
        }
        "validate" => {
            let Some(path) = args.next().map(PathBuf::from) else {
                usage();
                return ExitCode::from(2);
            };
            match tqsdk_wasm_host::registry::validate_extension_dir(&path) {
                Ok(report) => {
                    println!("{}", serde_json::to_string_pretty(&report).unwrap());
                    ExitCode::SUCCESS
                }
                Err(error) => {
                    eprintln!("invalid extension: {error}");
                    ExitCode::FAILURE
                }
            }
        }
        _ => {
            usage();
            ExitCode::from(2)
        }
    }
}
