#!/usr/bin/env bash
#
# 日常调试后端：TQ 免费行情 + CTP（默认 SimNow B 账户）。
#
# 与生产/soak 使用的 run/live 完全隔离：
#   gateway IPC : 14340
#   node HTTP   : 18091
#   run dir     : run/debug
#   build dir   : build（linux-default / linux-dev）
#
# 默认优先使用 config/debug.local.env；不存在时回退到 config/simnow_b.env。
# 这样不会复用 CTP 账户 A，避免和正在运行的 7 天 soak 抢登录。
#
# 用法：
#   ./scripts/run_debug.sh --build          # 构建并启动
#   ./scripts/run_debug.sh                  # 直接启动（二进制已存在）
#   ./scripts/run_debug.sh --generate-only  # 只生成 run/debug/*.toml
#
# 可用环境变量覆盖：
#   TQSDK_DEBUG_CONFIG, TQSDK_DEBUG_RUN_DIR, TQSDK_DEBUG_BUILD_DIR,
#   GW_PORT, HTTP_PORT, SYMBOLS, TQSDK_LOG_LEVEL
set -Eeuo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

if [[ -n "${TQSDK_DEBUG_CONFIG:-}" ]]; then
    CONFIG_FILE="$TQSDK_DEBUG_CONFIG"
elif [[ -f "$ROOT/config/debug.local.env" ]]; then
    CONFIG_FILE="$ROOT/config/debug.local.env"
elif [[ -f "$ROOT/config/simnow_b.env" ]]; then
    CONFIG_FILE="$ROOT/config/simnow_b.env"
else
    cat >&2 <<EOF
缺少调试账号配置。

请创建 config/debug.local.env（参考 config/live.local.env.example），
或确保 config/simnow_b.env 存在；也可以显式指定：
  TQSDK_DEBUG_CONFIG=/path/to/debug.env ./scripts/run_debug.sh
EOF
    exit 1
fi

export TQSDK_LIVE_CONFIG="$CONFIG_FILE"
export TQSDK_RUN_DIR="${TQSDK_DEBUG_RUN_DIR:-$ROOT/run/debug}"
export TQSDK_BUILD_DIR="${TQSDK_DEBUG_BUILD_DIR:-$ROOT/build}"
export GW_PORT="${GW_PORT:-14340}"
export HTTP_PORT="${HTTP_PORT:-18091}"
export SYMBOLS="${SYMBOLS:-SHFE.rb2701}"
export TQSDK_LOG_LEVEL="${TQSDK_LOG_LEVEL:-info}"
export KLINE_CACHE_MAX_BARS="${KLINE_CACHE_MAX_BARS:-50000}"

echo "debug config : $CONFIG_FILE"
echo "debug run dir: $TQSDK_RUN_DIR"
echo "gw/node      : 127.0.0.1:${GW_PORT} / 127.0.0.1:${HTTP_PORT}"

exec "$ROOT/scripts/run_live.sh" "$@"
