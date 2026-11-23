#!/usr/bin/env bash
#
# 每日 K 线归档：默认在夜盘结束后由 systemd timer / cron 调用。
# 只做最新窗口更新和派生；完整历史请用 archive_backfill_all.sh。
#
# 环境变量：
#   TQSDK_ARCHIVE_CONFIG       默认 config/archive.toml
#   TQSDK_ARCHIVE_CLI_BIN      默认 build/tqsdk-archive-cli（不存在则用 PATH）
#   TQSDK_ARCHIVE_LOCK         默认 run/archive.lock
set -Eeuo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIG="${TQSDK_ARCHIVE_CONFIG:-$ROOT/config/archive.toml}"
source "$ROOT/scripts/archive_cli_lib.sh"

if [[ ! -f "$CONFIG" ]]; then
    echo "缺少 archive 配置: $CONFIG" >&2
    echo "从 config/archive.toml.example 复制并修改。" >&2
    exit 1
fi
CLI="$(archive_cli_find "$ROOT")"

LOCK="${TQSDK_ARCHIVE_LOCK:-$ROOT/run/archive.lock}"
mkdir -p "$(dirname "$LOCK")"
exec 9>"$LOCK"
if ! flock -n 9; then
    echo "archive 已有任务在运行，跳过本次" >&2
    exit 0
fi

archive_cli_ensure_daemon "$CLI" "$CONFIG" all
skip_args=()
archive_cli_skip_args skip_args

echo "[archive] update latest native K-lines (multi-symbol batches)" >&2
if ! archive_cli_submit_and_wait "$CLI" "$CONFIG" update --all "${skip_args[@]}"; then
    echo "[archive] WARN: some series failed; state saved for next run" >&2
fi

echo "[archive] derive 1M/10m/3M/12M" >&2
archive_cli_submit_and_wait "$CLI" "$CONFIG" derive --all

echo "[archive] status" >&2
"$CLI" -c "$CONFIG" status
