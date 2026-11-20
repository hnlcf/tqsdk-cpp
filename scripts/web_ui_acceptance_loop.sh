#!/usr/bin/env bash
# Periodically run the real-node web smoke test and retain one artifact per run.
#
# Usage:
#   ./scripts/web_ui_acceptance_loop.sh --duration-sec 86400 --interval-sec 900
set -Eeuo pipefail

ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
DURATION=${TQSDK_UI_ACCEPT_DURATION_SEC:-86400}
INTERVAL=${TQSDK_UI_ACCEPT_INTERVAL_SEC:-900}
OUT_ROOT=${TQSDK_UI_ACCEPT_ROOT:-$ROOT/artifacts/web_ui_acceptance}
NODE_URL=${TQSDK_NODE_URL:-http://127.0.0.1:18081}

while (($#)); do
    case "$1" in
        --duration-sec) DURATION=$2; shift 2 ;;
        --interval-sec) INTERVAL=$2; shift 2 ;;
        --out) OUT_ROOT=$3; shift 2 ;;
        *) echo "unknown argument: $1" >&2; exit 2 ;;
    esac
done

mkdir -p "$OUT_ROOT"
start=$(date +%s)
run=0
while true; do
    now=$(date +%s)
    if ((now - start >= DURATION)); then
        break
    fi
    run=$((run + 1))
    out="$OUT_ROOT/run_$(date +%Y%m%d_%H%M%S)"
    echo "[$(date -Is)] run=$run node=$NODE_URL out=$out"
    if TQSDK_NODE_URL="$NODE_URL" TQSDK_UI_OUT="$out" "$ROOT/scripts/web_ui_acceptance.sh"; then
        echo "[$(date -Is)] PASS $out" | tee -a "$OUT_ROOT/results.log"
    else
        rc=$?
        echo "[$(date -Is)] FAIL rc=$rc $out" | tee -a "$OUT_ROOT/results.log"
    fi
    sleep "$INTERVAL"
done
