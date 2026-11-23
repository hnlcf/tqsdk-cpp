#!/usr/bin/env bash
#
# 每日 K 线归档：默认在夜盘结束后由 systemd timer / cron 调用。
# 只做“最新窗口”更新（每个 series 1 页，约 2000 根）；完整历史请用
# archive_backfill_all.sh。
#
# 环境变量：
#   TQSDK_ARCHIVE_CONFIG   默认 config/archive.toml
#   TQSDK_ARCHIVE_BIN      默认 build/tqsdk-archive（不存在则用 PATH）
#   TQSDK_ARCHIVE_LOCK     默认 run/archive.lock
set -Eeuo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIG="${TQSDK_ARCHIVE_CONFIG:-$ROOT/config/archive.toml}"
if [[ ! -f "$CONFIG" ]]; then
    echo "缺少 archive 配置: $CONFIG" >&2
    echo "从 config/archive.toml.example 复制并修改。" >&2
    exit 1
fi

if [[ -n "${TQSDK_ARCHIVE_BIN:-}" ]]; then
    BIN="$TQSDK_ARCHIVE_BIN"
elif [[ -x "$ROOT/build/tqsdk-archive" ]]; then
    BIN="$ROOT/build/tqsdk-archive"
elif [[ -x /opt/tqsdk-cpp/bin/tqsdk-archive ]]; then
    BIN="/opt/tqsdk-cpp/bin/tqsdk-archive"
elif command -v tqsdk-archive >/dev/null 2>&1; then
    BIN="$(command -v tqsdk-archive)"
else
    echo "找不到 tqsdk-archive 二进制" >&2
    exit 1
fi

LOCK="${TQSDK_ARCHIVE_LOCK:-$ROOT/run/archive.lock}"
mkdir -p "$(dirname "$LOCK")"
exec 9>"$LOCK"
if ! flock -n 9; then
    echo "archive 已有任务在运行，跳过本次" >&2
    exit 0
fi

echo "[archive] init"
"$BIN" -c "$CONFIG" init

skip_args=()
if [[ -n "${TQSDK_ARCHIVE_SKIP_PERIODS:-}" ]]; then
    read -r -a _skip_periods <<<"${TQSDK_ARCHIVE_SKIP_PERIODS}"
    for _period in "${_skip_periods[@]}"; do
        [[ -n "$_period" ]] && skip_args+=(--skip-period "$_period")
    done
fi

echo "[archive] update latest native K-lines (multi-symbol batches)"
# 某个 series 失败时仍继续 derive/status；状态已写入 series_state，下次续跑。
# update 会先读本地最新窗口，只写入新增/修订的 bar。
if ! "$BIN" -c "$CONFIG" update --all "${skip_args[@]}"; then
    echo "[archive] WARN: some series failed; state saved for next run" >&2
fi

echo "[archive] derive 1M/10m/3M/12M"
"$BIN" -c "$CONFIG" derive --all

echo "[archive] status"
"$BIN" -c "$CONFIG" status
