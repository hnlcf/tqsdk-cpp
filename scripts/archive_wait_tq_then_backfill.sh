#!/usr/bin/env bash
#
# 等待 TQ 历史 MD 可用，然后自动开始主连/指数优先 backfill。
#
# 该脚本只探测远端，不打开 archive.duckdb；真正可用后才启动
# archive_priority_backfill.sh，因此等待期间不会占用数据库。
#
# 环境变量：
#   TQSDK_ARCHIVE_CONFIG        archive 配置，默认 config/archive.toml
#   TQSDK_ARCHIVE_BIN            archive 二进制
#   TQSDK_WAIT_POLL_SECONDS      探测间隔，默认 60
#   TQSDK_WAIT_PROBE_SYMBOL      探测合约，默认 KQ.i@CFFEX.IF
#   TQSDK_WAIT_PROBE_PERIODS     探测周期，默认 "1d 1m"
#   TQSDK_WAIT_PROBE_BEFORE_NS   探测历史游标，默认 2017-01-01 CST（应有数据）
#   TQSDK_WAIT_REQUIRED_PASSES   连续成功轮数，默认 2
#   TQSDK_ARCHIVE_TARGET         priority 或 all，默认 priority
set -Eeuo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIG="${TQSDK_ARCHIVE_CONFIG:-$ROOT/config/archive.toml}"
if [[ ! -f "$CONFIG" ]]; then
    echo "缺少 archive 配置: $CONFIG" >&2
    exit 1
fi

if [[ -n "${TQSDK_ARCHIVE_BIN:-}" ]]; then
    BIN="$TQSDK_ARCHIVE_BIN"
elif [[ -x "$ROOT/build-archive-release/tqsdk-archive" ]]; then
    BIN="$ROOT/build-archive-release/tqsdk-archive"
elif [[ -x "$ROOT/build/tqsdk-archive" ]]; then
    BIN="$ROOT/build/tqsdk-archive"
elif command -v tqsdk-archive >/dev/null 2>&1; then
    BIN="$(command -v tqsdk-archive)"
else
    echo "找不到 tqsdk-archive 二进制" >&2
    exit 1
fi

WAIT_LOCK="${TQSDK_WAIT_LOCK:-$ROOT/run/archive_wait_tq.lock}"
mkdir -p "$(dirname "$WAIT_LOCK")"
exec 9>"$WAIT_LOCK"
if ! flock -n 9; then
    echo "archive TQ watcher 已在运行，跳过" >&2
    exit 0
fi

POLL_SECONDS="${TQSDK_WAIT_POLL_SECONDS:-60}"
PROBE_SYMBOL="${TQSDK_WAIT_PROBE_SYMBOL:-KQ.i@CFFEX.IF}"
PROBE_PERIODS="${TQSDK_WAIT_PROBE_PERIODS:-${TQSDK_WAIT_PROBE_PERIOD:-1d 1m}}"
PROBE_BEFORE_NS="${TQSDK_WAIT_PROBE_BEFORE_NS:-1483200000000000000}"
REQUIRED_PASSES="${TQSDK_WAIT_REQUIRED_PASSES:-2}"
TARGET="${TQSDK_ARCHIVE_TARGET:-priority}"

case "$TARGET" in
    priority) BACKFILL_SCRIPT="$ROOT/scripts/archive_priority_backfill.sh" ;;
    all)      BACKFILL_SCRIPT="$ROOT/scripts/archive_backfill_all.sh" ;;
    *)
        echo "TQSDK_ARCHIVE_TARGET 必须是 priority 或 all，当前为: $TARGET" >&2
        exit 1
        ;;
esac

echo "[wait-tq] watcher started pid=$$ target=$TARGET probe=$PROBE_SYMBOL periods=$PROBE_PERIODS before=$PROBE_BEFORE_NS passes=$REQUIRED_PASSES"
echo "[wait-tq] config=$CONFIG bin=$BIN"
echo "[wait-tq] waiting for TQ history availability; polling every ${POLL_SECONDS}s"

probe_out="$(mktemp)"
probe_err="$(mktemp)"
trap 'rm -f "$probe_out" "$probe_err"' EXIT

passes=0
while true; do
    : >"$probe_out"
    : >"$probe_err"
    ready=1
    probe_rc=0
    for period in $PROBE_PERIODS; do
        set +e
        timeout 60 "$BIN" -c "$CONFIG" fetch-one \
            --symbol "$PROBE_SYMBOL" --period "$period" \
            --before-ns "$PROBE_BEFORE_NS" \
            >"$probe_out" 2>"$probe_err"
        probe_rc=$?
        set -e
        # 不仅要 ok，还必须在已知有历史的日期拿到 bar；空页不能算可用。
        if [[ "$probe_rc" -ne 0 ]] ||
            ! jq -e '.ok == true and (.bars > 0)' "$probe_out" >/dev/null 2>&1; then
            ready=0
            break
        fi
    done

    if [[ "$ready" -eq 1 ]]; then
        passes=$((passes + 1))
        echo "[wait-tq] $(date '+%F %T') TQ probe passed ($passes/$REQUIRED_PASSES)"
        if [[ "$passes" -ge "$REQUIRED_PASSES" ]]; then
            echo "[wait-tq] $(date '+%F %T') TQ history ready; starting $TARGET backfill"
            set +e
            TQSDK_ARCHIVE_CONFIG="$CONFIG" \
            TQSDK_ARCHIVE_BIN="$BIN" \
            TQSDK_ARCHIVE_WORKERS="${TQSDK_ARCHIVE_WORKERS:-1}" \
                bash "$BACKFILL_SCRIPT"
            backfill_rc=$?
            set -e
            echo "[wait-tq] $(date '+%F %T') backfill finished rc=$backfill_rc"
            exit "$backfill_rc"
        fi
    else
        passes=0
        echo "[wait-tq] $(date '+%F %T') TQ not ready (probe rc=$probe_rc); waiting ${POLL_SECONDS}s"
        if [[ -s "$probe_err" ]]; then
            tail -n 2 "$probe_err" | sed 's/^/[wait-tq] /'
        fi
    fi
    sleep "$POLL_SECONDS"
done
