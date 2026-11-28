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

JOBS="${TQSDK_TIDY_JOBS:-$(nproc)}"
((JOBS > 0)) || JOBS=1
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

ACTIVE=0
SKIPPED=()
for file in "${FILES[@]}"; do
    file="$(realpath "$file")"
    # A CTP-disabled CI build intentionally has no compile command for CTP-only
    # translation units; skip those instead of failing the gate.
    if ! grep -Fq "\"file\": \"$file\"" "$BUILD/compile_commands.json"; then
        SKIPPED+=("$file")
        continue
    fi
    ACTIVE=$((ACTIVE + 1))
    printf '%s\n' "$file" >"$WORK/$ACTIVE.file"
done

# clang-tidy needs only compile_commands.json, never build products, so the
# files are independent. Each worker keeps its own log and exit status and the
# merged log preserves the original file order.
cat >"$WORK/worker.sh" <<'WORKER'
#!/usr/bin/env bash
set -uo pipefail
i=$1
work=$(dirname "$0")
file=$(cat "$work/$i.file")
{
    echo "== $file =="
    # shellcheck disable=SC2086
    "$TIDY_BIN" -p "$TIDY_BUILD" -checks="$TIDY_CHECKS" --header-filter='^$' \
        --warnings-as-errors='*' $TIDY_EXTRA "$file"
} >"$work/$i.log" 2>&1
echo $? >"$work/$i.rc"
WORKER
chmod +x "$WORK/worker.sh"

if ((ACTIVE > 0)); then
    seq 1 "$ACTIVE" |
        TIDY_BIN="$TIDY" TIDY_BUILD="$BUILD" TIDY_CHECKS="$CHECKS" \
            TIDY_EXTRA="${EXTRA_ARGS[*]:-}" \
            xargs -P "$JOBS" -n1 "$WORK/worker.sh"
fi

{
    echo "clang-tidy checks: $CHECKS"
    echo "files: $((ACTIVE + ${#SKIPPED[@]})) (parallel jobs: $JOBS)"
    for file in "${SKIPPED[@]}"; do
        echo "== $file (skipped: no compile command) =="
    done
    for i in $(seq 1 "$ACTIVE"); do
        cat "$WORK/$i.log"
    done
} >"$WORK/merged.log" 2>&1
tee "$LOG" <"$WORK/merged.log"

# The per-file statuses are read outside the output block: a pipeline would run
# it in a subshell and any `status=1` would be lost before the exit check.
status=0
for i in $(seq 1 "$ACTIVE"); do
    read -r rc_i <"$WORK/$i.rc"
    ((rc_i == 0)) || status=1
done

if ((status != 0)); then
    echo "clang-tidy: FAIL (log: $LOG)" >&2
    exit 1
fi
echo "clang-tidy: PASS (log: $LOG)"
