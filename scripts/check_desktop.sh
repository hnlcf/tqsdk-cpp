#!/usr/bin/env bash
# Static/unit checks for the Rust extension host and Tauri shell.
set -Eeuo pipefail

ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)

(cd "$ROOT/rust" && cargo test --workspace && cargo clippy --workspace --all-targets -- -D warnings)
(cd "$ROOT" && cargo check --manifest-path apps/desktop/src-tauri/Cargo.toml)

echo "desktop checks passed"
