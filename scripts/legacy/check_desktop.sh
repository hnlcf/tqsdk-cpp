#!/usr/bin/env bash
# Static/unit checks for the Rust extension host and Tauri shell.
set -Eeuo pipefail

ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)

(cd "$ROOT/board/extensions/host" && cargo test --workspace && cargo clippy --workspace --all-targets -- -D warnings)
(cd "$ROOT/board/apps/desktop" && cargo test --workspace && cargo clippy --workspace --all-targets -- -D warnings)
(cd "$ROOT/board" && pnpm typecheck)

for font in roboto-regular.woff2 roboto-medium.woff2 roboto-bold.woff2 simsun.woff2; do
    [[ -f "$ROOT/board/apps/web/public/fonts/$font" ]] || {
        echo "missing board font: $font (run board/scripts/prepare-fonts.sh)" >&2
        exit 2
    }
done

echo "desktop checks passed"
