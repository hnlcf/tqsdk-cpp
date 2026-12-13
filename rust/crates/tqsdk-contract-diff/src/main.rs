use serde_json::Value;
use std::env;
use std::path::PathBuf;
use std::process::ExitCode;
use tqsdk_contract::{Corpus, DiffReport, diff_corpora};

fn usage() -> ! {
    eprintln!(
        "tqsdk-contract-diff - Phase 0 golden corpus checker\n\n\
         Usage:\n\
           tqsdk-contract-diff check --corpus DIR [--json]\n\
           tqsdk-contract-diff self-test --corpus DIR [--json]\n\
           tqsdk-contract-diff diff --baseline DIR --candidate DIR [--json]\n"
    );
    std::process::exit(2);
}

fn take_value(args: &mut impl Iterator<Item = String>, name: &str) -> String {
    match args.next() {
        Some(value) => value,
        None => {
            eprintln!("{name} requires a value");
            usage();
        }
    }
}

fn print_value(value: &Option<Value>) -> String {
    match value {
        Some(value) => serde_json::to_string(value).unwrap_or_else(|_| "<invalid>".to_string()),
        None => "<missing>".to_string(),
    }
}

fn print_report(report: &DiffReport, as_json: bool) {
    if as_json {
        println!(
            "{}",
            serde_json::to_string_pretty(report).unwrap_or_else(|_| "{}".to_string())
        );
        return;
    }

    println!("{}", report.summary());
    for case_id in &report.missing {
        println!("  missing case: {case_id}");
    }
    for case_id in &report.extra {
        println!("  extra case:   {case_id}");
    }
    for difference in report.hard.iter().take(100) {
        println!(
            "  DIFF {} ({})\n    baseline: {}\n    candidate: {}",
            difference.path,
            difference.kind,
            print_value(&difference.baseline),
            print_value(&difference.candidate)
        );
    }
    if report.hard.len() > 100 {
        println!("  ... {} more hard differences", report.hard.len() - 100);
    }
    for difference in report.advisory.iter().take(20) {
        println!("  advisory {}: {}", difference.path, difference.kind);
    }
}

fn main() -> ExitCode {
    let mut args = env::args().skip(1);
    let Some(command) = args.next() else {
        usage();
    };

    let mut corpus: Option<PathBuf> = None;
    let mut baseline: Option<PathBuf> = None;
    let mut candidate: Option<PathBuf> = None;
    let mut as_json = false;

    while let Some(argument) = args.next() {
        match argument.as_str() {
            "--corpus" => corpus = Some(PathBuf::from(take_value(&mut args, "--corpus"))),
            "--baseline" => baseline = Some(PathBuf::from(take_value(&mut args, "--baseline"))),
            "--candidate" => candidate = Some(PathBuf::from(take_value(&mut args, "--candidate"))),
            "--json" => as_json = true,
            "--help" | "-h" => usage(),
            other => {
                eprintln!("unknown argument: {other}");
                usage();
            }
        }
    }

    match command.as_str() {
        "check" => {
            let Some(corpus) = corpus else {
                eprintln!("check requires --corpus DIR");
                return ExitCode::from(2);
            };
            match Corpus::load(&corpus) {
                Ok(corpus) => {
                    let report = corpus.self_diff();
                    if as_json {
                        println!(
                            "{}",
                            serde_json::to_string_pretty(&report)
                                .unwrap_or_else(|_| "{}".to_string())
                        );
                    } else {
                        println!(
                            "corpus={} records={} cases={} root={}",
                            corpus.manifest.corpus,
                            corpus.records.len(),
                            corpus.manifest.cases.len(),
                            corpus.root.display()
                        );
                    }
                    if report.is_clean() {
                        ExitCode::SUCCESS
                    } else {
                        ExitCode::from(1)
                    }
                }
                Err(error) => {
                    eprintln!("{error}");
                    ExitCode::from(2)
                }
            }
        }
        "self-test" => {
            let Some(corpus) = corpus else {
                eprintln!("self-test requires --corpus DIR");
                return ExitCode::from(2);
            };
            match Corpus::load(&corpus) {
                Ok(corpus) => {
                    let report = corpus.self_diff();
                    print_report(&report, as_json);
                    if report.is_clean() {
                        ExitCode::SUCCESS
                    } else {
                        ExitCode::from(1)
                    }
                }
                Err(error) => {
                    eprintln!("{error}");
                    ExitCode::from(2)
                }
            }
        }
        "diff" => {
            let (Some(baseline), Some(candidate)) = (baseline, candidate) else {
                eprintln!("diff requires --baseline DIR and --candidate DIR");
                return ExitCode::from(2);
            };
            let baseline = match Corpus::load(&baseline) {
                Ok(corpus) => corpus,
                Err(error) => {
                    eprintln!("{error}");
                    return ExitCode::from(2);
                }
            };
            let candidate = match Corpus::load(&candidate) {
                Ok(corpus) => corpus,
                Err(error) => {
                    eprintln!("{error}");
                    return ExitCode::from(2);
                }
            };
            let report = diff_corpora(&baseline, &candidate);
            print_report(&report, as_json);
            if report.is_clean() {
                ExitCode::SUCCESS
            } else {
                ExitCode::from(1)
            }
        }
        other => {
            eprintln!("unknown command: {other}");
            usage();
        }
    }
}
