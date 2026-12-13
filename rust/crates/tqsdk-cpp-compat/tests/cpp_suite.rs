use std::path::{Path, PathBuf};
use std::process::Command;

fn cpp_test_binary() -> Option<PathBuf> {
    if let Some(path) = std::env::var_os("TQSDK_CPP_TESTS") {
        let path = PathBuf::from(path);
        return path.is_file().then_some(path);
    }
    let manifest = Path::new(env!("CARGO_MANIFEST_DIR"));
    let root = manifest.join("../../..");
    [
        root.join("build/tqsdk_tests"),
        root.join("build-package/tqsdk_tests"),
    ]
    .into_iter()
    .find(|path| path.is_file())
}

fn count_cpp_tests(binary: &Path) -> usize {
    let output = Command::new(binary)
        .arg("--gtest_list_tests")
        .output()
        .expect("list C++ tests");
    assert!(
        output.status.success(),
        "gtest list failed: {}",
        String::from_utf8_lossy(&output.stderr)
    );
    String::from_utf8_lossy(&output.stdout)
        .lines()
        .filter(|line| line.starts_with("  "))
        .count()
}

#[test]
fn legacy_cpp_suite_executes_under_cargo_test() {
    let Some(binary) = cpp_test_binary() else {
        eprintln!("skip: build/tqsdk_tests not found (set TQSDK_CPP_TESTS to override)");
        return;
    };
    let listed = count_cpp_tests(&binary);
    assert!(
        listed >= 400,
        "legacy C++ suite unexpectedly small: {listed} tests"
    );

    // TQ network tests are environment-gated in CTest as well. Everything else,
    // including channel/data/gateway/serve/trading/CTP fixture tests, runs here.
    let output = Command::new(&binary)
        .arg("--gtest_brief=1")
        .arg("--gtest_filter=-TqMdNetwork.*")
        .output()
        .expect("run C++ suite");
    let stdout = String::from_utf8_lossy(&output.stdout);
    let stderr = String::from_utf8_lossy(&output.stderr);
    assert!(
        output.status.success(),
        "legacy C++ suite failed\nstdout:\n{stdout}\nstderr:\n{stderr}"
    );
    assert!(
        stdout.contains("PASSED") || stderr.contains("PASSED"),
        "legacy C++ suite produced no PASSED marker\nstdout:\n{stdout}\nstderr:\n{stderr}"
    );
    eprintln!("legacy C++ suite: {listed} listed tests executed");
}
