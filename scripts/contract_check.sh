#!/usr/bin/env bash
# Phase 0 contract gate: inventory/source parity, deterministic golden corpus,
# and the Rust differential-test skeleton.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SKIP_RUST=0
for arg in "$@"; do
    case "$arg" in
        --skip-rust) SKIP_RUST=1 ;;
        --help|-h)
            echo "Usage: $0 [--skip-rust]"
            exit 0
            ;;
        *)
            echo "unknown argument: $arg" >&2
            exit 2
            ;;
    esac
done

step() {
    printf '\n== %s ==\n' "$*"
}

step "contract inventory vs source"
python3 "$ROOT/tools/contract_inventory/check_contracts.py"

CAPTURE="${TQSDK_CONTRACT_CAPTURE:-}"
if [[ -z "$CAPTURE" ]]; then
    for candidate in "$ROOT/build/tqsdk-contract-capture" "$ROOT/build-ui/tqsdk-contract-capture"; do
        if [[ -x "$candidate" ]]; then
            CAPTURE="$candidate"
            break
        fi
    done
fi

if [[ -z "$CAPTURE" ]]; then
    BUILD_DIR="${TQSDK_BUILD_DIR:-$ROOT/build}"
    if [[ -f "$BUILD_DIR/build.ninja" ]]; then
        step "building tqsdk-contract-capture in $BUILD_DIR"
        cmake --build "$BUILD_DIR" --target tqsdk-contract-capture -j"${TQSDK_BUILD_JOBS:-2}"
        CAPTURE="$BUILD_DIR/tqsdk-contract-capture"
    fi
fi

if [[ -z "$CAPTURE" || ! -x "$CAPTURE" ]]; then
    echo "missing tqsdk-contract-capture; build target or set TQSDK_CONTRACT_CAPTURE" >&2
    exit 1
fi

# The ASan build is the normal local build. Leak detection is disabled only for
# this capture process; the corpus gate is about wire/DB/config behavior, while
# the normal CTest sanitizer jobs still cover leaks.
if [[ "${ASAN_OPTIONS:-}" != *detect_leaks=* ]]; then
    export ASAN_OPTIONS="${ASAN_OPTIONS:+$ASAN_OPTIONS:}detect_leaks=0"
fi

step "golden corpus determinism"
"$CAPTURE" --check --out "$ROOT/contracts/golden"

if [[ "$SKIP_RUST" -eq 0 ]]; then
    if ! command -v cargo >/dev/null 2>&1; then
        echo "cargo not found; use --skip-rust only if Rust tooling is intentionally unavailable" >&2
        exit 1
    fi
    step "rust workspace tests"
    cargo test --offline --manifest-path "$ROOT/rust/Cargo.toml"
    step "rust clippy"
    cargo clippy --offline --manifest-path "$ROOT/rust/Cargo.toml" --all-targets -- -D warnings
    step "rust corpus self-test"
    cargo run --quiet --offline --manifest-path "$ROOT/rust/Cargo.toml" \
        -p tqsdk-contract-diff -- self-test --corpus "$ROOT/contracts/golden"
fi

step "Phase 0 contract gate passed"
