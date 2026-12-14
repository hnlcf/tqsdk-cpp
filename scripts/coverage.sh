#!/usr/bin/env bash
# Run workspace coverage with cargo-llvm-cov.
#
# Requirements:
#   rustup component add llvm-tools-preview
#   cargo install cargo-llvm-cov --locked
#   duckdb CLI on PATH for tqsdk-archive native tests
set -Eeuo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
export TQSDK_CTP_BRIDGE_LIB_DIR="${TQSDK_CTP_BRIDGE_LIB_DIR:-$ROOT/build-backend}"
export LD_LIBRARY_PATH="$TQSDK_CTP_BRIDGE_LIB_DIR${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"

if ! cargo llvm-cov --version >/dev/null 2>&1; then
    echo "error: cargo-llvm-cov is not installed" >&2
    echo "install: rustup component add llvm-tools-preview && cargo install cargo-llvm-cov --locked" >&2
    exit 1
fi

MIN_LINES="${TQSDK_COVERAGE_MIN_LINES:-60}"
mkdir -p "$ROOT/coverage"
cd "$ROOT"
cargo llvm-cov --workspace --lcov --output-path "$ROOT/coverage/lcov.info" "$@"
set -o pipefail
cargo llvm-cov report --summary-only --fail-under-lines "$MIN_LINES" \
    | tee "$ROOT/coverage/summary.txt"
