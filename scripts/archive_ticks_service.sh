#!/usr/bin/env bash
#
# 归档守护进程：同一个进程同时提供 HTTP 查询和 tick 采集。
# K 线每日更新由 archive_daily.sh 在夜盘结束后单独运行；两者不能同时持有
# DuckDB，所以在定时任务执行前需要先停掉本服务。
set -Eeuo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIG="${TQSDK_ARCHIVE_CONFIG:-$ROOT/config/archive.toml}"
if [[ ! -f "$CONFIG" ]]; then
    echo "缺少 archive 配置: $CONFIG" >&2
    exit 1
fi
BIN="${TQSDK_ARCHIVE_BIN:-$ROOT/build/tqsdk-archive}"
if [[ ! -x "$BIN" ]]; then
    if [[ -x /opt/tqsdk-cpp/bin/tqsdk-archive ]]; then
        BIN="/opt/tqsdk-cpp/bin/tqsdk-archive"
    else
        BIN="$(command -v tqsdk-archive || true)"
    fi
fi
if [[ -z "$BIN" || ! -x "$BIN" ]]; then
    echo "找不到 tqsdk-archive 二进制" >&2
    exit 1
fi

exec "$BIN" -c "$CONFIG" serve --collect-ticks --all
