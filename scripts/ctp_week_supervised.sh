#!/usr/bin/env bash
# Keep a CTP week soak alive across transient monitor/gw/node exits.
#
# Usage:
#   ./scripts/ctp_week_supervised.sh [--out-dir artifacts/ctp_week_044] [--days 7]
#
# The supervisor itself should be started with setsid/nohup or systemd. It
# preserves the existing artifact directory and writes a supervisor log next to
# it; the underlying ctp_week_soak.py creates one JSONL/log set per restart.
set -Eeuo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUT_DIR="${TQSDK_SOAK_OUT_DIR:-$ROOT/artifacts/ctp_week_044}"
DAYS="${TQSDK_SOAK_DAYS:-7}"
INTERVAL="${TQSDK_SOAK_INTERVAL:-15}"
RESTART_DELAY="${TQSDK_SOAK_RESTART_DELAY:-60}"
BUILD_DIR="${TQSDK_SOAK_BUILD_DIR:-$ROOT/build-041}"
GW_BIN="${TQSDK_SOAK_GW_BIN:-$ROOT/rust/target/debug/tqsdk-gw-rs}"
NODE_BIN="${TQSDK_SOAK_NODE_BIN:-$ROOT/rust/target/debug/tqsdk-node-rs}"
GW_CONFIG="${TQSDK_SOAK_GW_CONFIG:-$ROOT/run/live/gw.toml}"
NODE_CONFIG="${TQSDK_SOAK_NODE_CONFIG:-$ROOT/run/live/node.toml}"
NODE_URL="${TQSDK_SOAK_NODE_URL:-http://127.0.0.1:18081}"

while [[ $# -gt 0 ]]; do
    case "$1" in
    --out-dir) OUT_DIR=$2; shift 2 ;;
    --days) DAYS=$2; shift 2 ;;
    --interval) INTERVAL=$2; shift 2 ;;
    --restart-delay) RESTART_DELAY=$2; shift 2 ;;
    --build-dir) BUILD_DIR=$2; shift 2 ;;
    --gw-bin) GW_BIN=$2; shift 2 ;;
    --node-bin) NODE_BIN=$2; shift 2 ;;
    --gw-config) GW_CONFIG=$2; shift 2 ;;
    --node-config) NODE_CONFIG=$2; shift 2 ;;
    --node-url) NODE_URL=$2; shift 2 ;;
    -h|--help)
        sed -n '2,12p' "$0" | sed 's/^# \{0,1\}//'
        exit 0
        ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
    esac
done

mkdir -p "$OUT_DIR"
LOCK="$OUT_DIR/.supervisor.lock"
exec 9>"$LOCK"
if ! flock -n 9; then
    echo "another supervisor already owns $LOCK" >&2
    exit 2
fi
SUP_LOG="$OUT_DIR/supervisor.log"
exec >> >(tee -a "$SUP_LOG") 2>&1
echo "[$(date -Is)] supervisor start out=$OUT_DIR days=$DAYS build=$BUILD_DIR"

for path in "$GW_BIN" "$NODE_BIN" "$GW_CONFIG" "$NODE_CONFIG"; do
    [[ -f "$path" ]] || { echo "missing required file: $path" >&2; exit 2; }
done

START=$(date +%s)
DEADLINE=$((START + DAYS * 86400))
attempt=0
while :; do
    now=$(date +%s)
    remaining=$((DEADLINE - now))
    if (( remaining <= 0 )); then
        echo "[$(date -Is)] supervisor deadline reached"
        break
    fi
    attempt=$((attempt + 1))
    echo "[$(date -Is)] soak attempt=$attempt remaining=${remaining}s"
    set +e
    python3 "$ROOT/scripts/ctp_week_soak.py" \
        --days "$DAYS" \
        --duration "$remaining" \
        --interval "$INTERVAL" \
        --node-url "$NODE_URL" \
        --out-dir "$OUT_DIR" \
        --gw-bin "$GW_BIN" \
        --node-bin "$NODE_BIN" \
        --gw-config "$GW_CONFIG" \
        --node-config "$NODE_CONFIG" \
        --execute
    rc=$?
    set -e
    echo "[$(date -Is)] soak attempt=$attempt exit=$rc"
    if (( rc == 0 )); then
        # A clean exit before the deadline means the monitor completed its
        # requested duration; no restart is needed.
        now=$(date +%s)
        (( now >= DEADLINE )) && break
    fi
    sleep "$RESTART_DELAY"
done
echo "[$(date -Is)] supervisor finished"
