#!/usr/bin/env bash
#
# 首次完整 K 线回填：每个合约的所有 TQ 原生周期向前翻到底。
# 该命令可能持续数小时；可随时中断，之后重新执行会从 series_state 记录
# 的最早位置继续。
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

LOCK="${TQSDK_ARCHIVE_LOCK:-$ROOT/run/archive.lock}"
mkdir -p "$(dirname "$LOCK")"
exec 9>"$LOCK"
if ! flock -n 9; then
    echo "archive 已有任务在运行，跳过" >&2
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

# 上游偶发超时不应中止整批；series_state 会保留断点，下一轮继续。
for pass in 1 2 3; do
    echo "[archive] full backfill pass $pass" >&2
    if "$BIN" -c "$CONFIG" backfill --all --max-pages 0 \
        --workers "${TQSDK_ARCHIVE_WORKERS:-1}" "${skip_args[@]}"; then
        break
    fi
    echo "[archive] WARN: pass $pass had failures; retrying" >&2
    sleep 30
done

"$BIN" -c "$CONFIG" derive --all
"$BIN" -c "$CONFIG" status
