use serde_json::json;
use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::{SystemTime, UNIX_EPOCH};

fn repo_root() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../..")
        .canonicalize()
        .expect("repository root must resolve")
}

fn corpus_dir() -> PathBuf {
    repo_root().join("contracts/golden")
}

fn binary() -> &'static str {
    env!("CARGO_BIN_EXE_tqsdk-contract-diff")
}

fn manifest(record_count: usize) -> serde_json::Value {
    json!({
        "schema_version": 1,
        "corpus": "unit-test",
        "phase": "phase-0",
        "generated_by": "test",
        "baseline": {
            "git_commit": "7b75da12ee8ca599de87e219e5c9769b10f7c401",
            "version": "0.5.1"
        },
        "cases": [
            {
                "id": "unit",
                "file": "unit.jsonl",
                "kind": "jsonl",
                "key": "case_id",
                "category": "unit",
                "records": record_count
            }
        ]
    })
}

fn make_corpus(name: &str, value: i64) -> PathBuf {
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .expect("clock")
        .as_nanos();
    let root = std::env::temp_dir().join(format!(
        "tqsdk-contract-diff-{name}-{}-{stamp}",
        std::process::id()
    ));
    fs::create_dir_all(&root).expect("create temp corpus");
    fs::write(
        root.join("manifest.json"),
        serde_json::to_vec_pretty(&manifest(1)).expect("manifest json"),
    )
    .expect("write manifest");
    let record = json!({
        "case_id": "unit.record",
        "kind": "unit",
        "compare": "exact",
        "volatile_paths": [],
        "body": {"value": value}
    });
    fs::write(
        root.join("unit.jsonl"),
        format!("{}\n", serde_json::to_string(&record).expect("record json")),
    )
    .expect("write record");
    root
}

#[test]
fn check_accepts_the_frozen_corpus() {
    let output = Command::new(binary())
        .args(["check", "--corpus"])
        .arg(corpus_dir())
        .output()
        .expect("run check");
    assert!(
        output.status.success(),
        "check failed: {}",
        String::from_utf8_lossy(&output.stderr)
    );
    let stdout = String::from_utf8_lossy(&output.stdout);
    assert!(stdout.contains("records="), "unexpected output: {stdout}");
}

#[test]
fn self_test_accepts_the_frozen_corpus() {
    let output = Command::new(binary())
        .args(["self-test", "--corpus"])
        .arg(corpus_dir())
        .output()
        .expect("run self-test");
    assert!(
        output.status.success(),
        "self-test failed: {}",
        String::from_utf8_lossy(&output.stderr)
    );
    assert!(String::from_utf8_lossy(&output.stdout).contains("no hard differences"));
}

#[test]
fn diff_exits_nonzero_for_a_changed_value() {
    let baseline = make_corpus("baseline", 1);
    let candidate = make_corpus("candidate", 2);
    let output = Command::new(binary())
        .args(["diff", "--baseline"])
        .arg(&baseline)
        .arg("--candidate")
        .arg(&candidate)
        .output()
        .expect("run diff");
    let _ = fs::remove_dir_all(&baseline);
    let _ = fs::remove_dir_all(&candidate);
    assert_eq!(output.status.code(), Some(1));
    let stdout = String::from_utf8_lossy(&output.stdout);
    assert!(
        stdout.contains("unit.record"),
        "unexpected output: {stdout}"
    );
    assert!(stdout.contains("FAIL"), "unexpected output: {stdout}");
}

#[test]
fn diff_accepts_identical_corpora() {
    let baseline = make_corpus("same-a", 7);
    let candidate = make_corpus("same-b", 7);
    let output = Command::new(binary())
        .args(["diff", "--baseline"])
        .arg(&baseline)
        .arg("--candidate")
        .arg(&candidate)
        .output()
        .expect("run diff");
    let _ = fs::remove_dir_all(&baseline);
    let _ = fs::remove_dir_all(&candidate);
    assert!(
        output.status.success(),
        "diff failed: {}",
        String::from_utf8_lossy(&output.stderr)
    );
}
