#!/usr/bin/env bash
#
# 优先回填主连（FUTURE_CONT）和指数（FUTURE_INDEX）合约。
# 复用同一个 archive.duckdb，不删除已有数据；append-only + series_state 续跑。
set -Eeuo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIG="${TQSDK_ARCHIVE_CONFIG:-$ROOT/config/archive.toml}"
if [[ ! -f "$CONFIG" ]]; then
    echo "缺少 archive 配置: $CONFIG" >&2
    exit 1
fi
BIN="${TQSDK_ARCHIVE_BIN:-$ROOT/build-archive-release/tqsdk-archive}"
if [[ ! -x "$BIN" ]]; then
    BIN="$ROOT/build/tqsdk-archive"
fi
if [[ ! -x "$BIN" ]]; then
    BIN="$(command -v tqsdk-archive || true)"
fi
if [[ -z "$BIN" || ! -x "$BIN" ]]; then
    echo "找不到 tqsdk-archive 二进制" >&2
    exit 1
fi

LOCK="${TQSDK_ARCHIVE_LOCK:-$ROOT/run/archive_priority.lock}"
mkdir -p "$(dirname "$LOCK")"
exec 9>"$LOCK"
if ! flock -n 9; then
    echo "archive priority 任务已在运行，跳过" >&2
    exit 0
fi

"$BIN" -c "$CONFIG" init

skip_args=()
if [[ -n "${TQSDK_ARCHIVE_SKIP_PERIODS:-}" ]]; then
    read -r -a _skip_periods <<<"${TQSDK_ARCHIVE_SKIP_PERIODS}"
    for _period in "${_skip_periods[@]}"; do
        [[ -n "$_period" ]] && skip_args+=(--skip-period "$_period")
    done
fi

for pass in 1 2 3; do
    echo "[archive] priority backfill pass $pass" >&2
    if "$BIN" -c "$CONFIG" backfill --all --priority --max-pages 0 \
        --workers "${TQSDK_ARCHIVE_WORKERS:-1}" "${skip_args[@]}"; then
        break
    fi
    echo "[archive] WARN: priority pass $pass had failures; retrying" >&2
    sleep 30
done

"$BIN" -c "$CONFIG" derive --all --priority
"$BIN" -c "$CONFIG" status
