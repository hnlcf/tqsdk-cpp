#!/usr/bin/env bash
# Continuous read-only CTP session soak against the deployed node service.
set -Eeuo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TQSDK_HOME="${TQSDK_HOME:-/home/hnlcf/Applications/tqsdk}"
OUT_DIR="${TQSDK_SOAK_OUT_DIR:-$TQSDK_HOME/logs/live_soak}"
mkdir -p "$OUT_DIR"
STAMP="$(date +%Y%m%d_%H%M%S)"
exec python3 "$ROOT/scripts/ctp_session_soak.py" \
    --node-url "${TQSDK_NODE_URL:-http://127.0.0.1:18081}" \
    --duration "${TQSDK_SOAK_DURATION:-604800}" \
    --interval "${TQSDK_SOAK_INTERVAL:-5}" \
    --startup-timeout "${TQSDK_SOAK_STARTUP_TIMEOUT:-900}" \
    --out "$OUT_DIR/ctp_session_${STAMP}.jsonl"
