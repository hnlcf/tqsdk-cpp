#!/usr/bin/env bash
#
# 优先回填主连（FUTURE_CONT）和指数（FUTURE_INDEX）合约。
# 通过 daemon job 执行，不再启动第二个 DuckDB writer。
set -Eeuo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIG="${TQSDK_ARCHIVE_CONFIG:-$ROOT/config/archive.toml}"
source "$ROOT/scripts/archive_cli_lib.sh"

if [[ ! -f "$CONFIG" ]]; then
    echo "缺少 archive 配置: $CONFIG" >&2
    exit 1
fi
CLI="$(archive_cli_find "$ROOT")"

LOCK="${TQSDK_ARCHIVE_LOCK:-$ROOT/run/archive_priority.lock}"
mkdir -p "$(dirname "$LOCK")"
exec 9>"$LOCK"
if ! flock -n 9; then
    echo "archive priority 任务已在运行，跳过" >&2
    exit 0
fi

archive_cli_ensure_daemon "$CLI" "$CONFIG" priority
skip_args=()
archive_cli_skip_args skip_args

for pass in 1 2 3; do
    echo "[archive] priority backfill pass $pass" >&2
    if archive_cli_submit_and_wait "$CLI" "$CONFIG" backfill \
        --all --priority --max-pages 0 \
        --workers "${TQSDK_ARCHIVE_WORKERS:-1}" "${skip_args[@]}"; then
        break
    fi
    echo "[archive] WARN: priority pass $pass had failures; retrying" >&2
    sleep 30
done

archive_cli_submit_and_wait "$CLI" "$CONFIG" derive --all --priority
"$CLI" -c "$CONFIG" status
