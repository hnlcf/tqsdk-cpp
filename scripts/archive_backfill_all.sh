#!/usr/bin/env bash
#
# 首次完整 K 线回填：每个合约的所有 TQ 原生周期向前翻到底。
# 通过 tqsdk-archive-cli 提交到长期 daemon；daemon 是唯一 DuckDB writer。
set -Eeuo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIG="${TQSDK_ARCHIVE_CONFIG:-$ROOT/config/archive.toml}"
source "$ROOT/scripts/archive_cli_lib.sh"

if [[ ! -f "$CONFIG" ]]; then
    echo "缺少 archive 配置: $CONFIG" >&2
    exit 1
fi
CLI="$(archive_cli_find "$ROOT")"

LOCK="${TQSDK_ARCHIVE_LOCK:-$ROOT/run/archive.lock}"
mkdir -p "$(dirname "$LOCK")"
exec 9>"$LOCK"
if ! flock -n 9; then
    echo "archive 已有任务在运行，跳过" >&2
    exit 0
fi

archive_cli_ensure_daemon "$CLI" "$CONFIG" all
skip_args=()
archive_cli_skip_args skip_args

for pass in 1 2 3; do
    echo "[archive] full backfill pass $pass" >&2
    if archive_cli_submit_and_wait "$CLI" "$CONFIG" backfill \
        --all --max-pages 0 --workers "${TQSDK_ARCHIVE_WORKERS:-1}" "${skip_args[@]}"; then
        break
    fi
    echo "[archive] WARN: pass $pass had failures; retrying" >&2
    sleep 30
done

echo "[archive] derive 1M/10m/3M/12M" >&2
archive_cli_submit_and_wait "$CLI" "$CONFIG" derive --all
"$CLI" -c "$CONFIG" status
