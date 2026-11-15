#!/usr/bin/env bash
# Static-analysis gate. The default check set is intentionally conservative:
# analyzer + bugprone diagnostics are actionable and fast enough for CI.
#
#   ./scripts/clang_tidy.sh                  # all src/*.cpp
#   ./scripts/clang_tidy.sh src/ipc/tls_channel.cpp
set -Eeuo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD="${TQSDK_TIDY_BUILD_DIR:-$ROOT/build-ui}"
CHECKS="${TQSDK_TIDY_CHECKS:--*,bugprone-use-after-move,bugprone-dangling-handle,bugprone-sizeof-expression,bugprone-undefined-memory-manipulation}"
TIDY="${CLANG_TIDY:-clang-tidy}"
EXTRA_ARGS=()
if [[ -n "${TQSDK_TIDY_EXTRA_ARGS:-}" ]]; then
    read -r -a EXTRA_ARGS <<<"$TQSDK_TIDY_EXTRA_ARGS"
fi
LOG="${TQSDK_TIDY_LOG:-$ROOT/artifacts/static/clang-tidy.log}"
mkdir -p "$(dirname "$LOG")"

if ! command -v "$TIDY" >/dev/null; then
    echo "$TIDY missing" >&2
    exit 2
fi
TIDY_MAJOR="$("$TIDY" --version | sed -n 's/.*version \([0-9][0-9]*\).*/\1/p' | head -1)"
if [[ -z "$TIDY_MAJOR" ]]; then
    TIDY_MAJOR=0
fi
if ((TIDY_MAJOR < 19)) && [[ "${TQSDK_TIDY_STRICT:-0}" != "1" ]]; then
    echo "clang-tidy $TIDY_MAJOR < 19; static analysis skipped on this image"
    exit 0
fi
if [[ ! -f "$BUILD/compile_commands.json" ]]; then
    echo "missing $BUILD/compile_commands.json; configure with CMAKE_EXPORT_COMPILE_COMMANDS=ON" >&2
    exit 2
fi

if (($# > 0)); then
    mapfile -t FILES < <(printf '%s\n' "$@")
else
    mapfile -t FILES < <(find "$ROOT/src" "$ROOT/apps" -name '*.cpp' -type f -print | sort)
fi

{
    echo "clang-tidy checks: $CHECKS"
    echo "files: ${#FILES[@]}"
    for file in "${FILES[@]}"; do
        file="$(realpath "$file")"
        # A CTP-disabled CI build intentionally has no compile command for
        # CTP-only translation units; skip those instead of failing the gate.
        if ! grep -Fq "\"file\": \"$file\"" "$BUILD/compile_commands.json"; then
            echo "== $file (skipped: no compile command) =="
            continue
        fi
        echo "== $file =="
        "$TIDY" -p "$BUILD" -checks="$CHECKS" --header-filter='^$' --warnings-as-errors='*' "${EXTRA_ARGS[@]}" "$file"
    done
} 2>&1 | tee "$LOG"
echo "clang-tidy: PASS (log: $LOG)"
