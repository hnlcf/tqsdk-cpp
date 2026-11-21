#!/usr/bin/env bash
#
# 日常调试：启动 run/debug 后端 + Board Web（默认 5180）。
#
# 后端端口：gw 14340 / node 18091
# Web 端口：5180
#
# 用法：
#   ./scripts/run_debug_web.sh --build
#
# 退出时脚本会终止它启动的后端进程；独立运行时用 run_debug.sh。
set -Eeuo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

if [[ -n "${TQSDK_DEBUG_CONFIG:-}" ]]; then
    CONFIG_FILE="$TQSDK_DEBUG_CONFIG"
elif [[ -f "$ROOT/config/debug.local.env" ]]; then
    CONFIG_FILE="$ROOT/config/debug.local.env"
elif [[ -f "$ROOT/config/simnow_b.env" ]]; then
    CONFIG_FILE="$ROOT/config/simnow_b.env"
else
    echo "缺少调试账号配置：请创建 config/debug.local.env 或 config/simnow_b.env" >&2
    exit 1
fi

export TQSDK_LIVE_CONFIG="$CONFIG_FILE"
export TQSDK_RUN_DIR="${TQSDK_DEBUG_RUN_DIR:-$ROOT/run/debug}"
export TQSDK_BUILD_DIR="${TQSDK_DEBUG_BUILD_DIR:-$ROOT/build-041}"
export GW_PORT="${GW_PORT:-14340}"
export HTTP_PORT="${HTTP_PORT:-18091}"
export SYMBOLS="${SYMBOLS:-SHFE.rb2701}"
export TQSDK_LOG_LEVEL="${TQSDK_LOG_LEVEL:-info}"
export TQSDK_HTTP_PORT="$HTTP_PORT"
export TQSDK_WEB_PORT="${TQSDK_WEB_PORT:-5180}"
export TQSDK_WEB_LOG="${TQSDK_WEB_LOG:-$TQSDK_RUN_DIR/logs/web.log}"

exec "$ROOT/scripts/run_web.sh" "$@"
