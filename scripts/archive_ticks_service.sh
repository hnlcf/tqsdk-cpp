#!/usr/bin/env bash
#
# 归档 daemon：单进程持有 DuckDB，同时提供 HTTP 查询、tick 采集和
# 最新 K 线定时 update。深历史 backfill/derive 通过 tqsdk-archive-cli
# 提交为 daemon job，不需要停止本 daemon。
set -Eeuo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIG="${TQSDK_ARCHIVE_CONFIG:-$ROOT/config/archive.toml}"
if [[ ! -f "$CONFIG" ]]; then
    echo "缺少 archive 配置: $CONFIG" >&2
    exit 1
fi
BIN="${TQSDK_ARCHIVED_BIN:-$ROOT/build/tqsdk-archived}"
if [[ ! -x "$BIN" ]]; then
    if [[ -x /opt/tqsdk-cpp/bin/tqsdk-archived ]]; then
        BIN="/opt/tqsdk-cpp/bin/tqsdk-archived"
    else
        BIN="$(command -v tqsdk-archived || true)"
    fi
fi
if [[ -z "$BIN" || ! -x "$BIN" ]]; then
    echo "找不到 tqsdk-archived 二进制" >&2
    exit 1
fi

skip_args=()
if [[ -n "${TQSDK_ARCHIVE_SKIP_PERIODS:-}" ]]; then
    read -r -a _skip_periods <<<"${TQSDK_ARCHIVE_SKIP_PERIODS}"
    for _period in "${_skip_periods[@]}"; do
        [[ -n "$_period" ]] && skip_args+=(--skip-period "$_period")
    done
fi

exec "$BIN" -c "$CONFIG" \
    --collect-ticks --all \
    --update-interval-seconds "${TQSDK_ARCHIVE_UPDATE_INTERVAL_SECONDS:-1800}" \
    "${skip_args[@]}"
