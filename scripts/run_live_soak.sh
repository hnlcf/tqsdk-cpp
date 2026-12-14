#!/usr/bin/env bash
# Continuous read-only CTP session soak against the deployed node service.
set -Eeuo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
if [[ -f "$SCRIPT_DIR/ctp_session_soak.py" ]]; then
    SOAK_SCRIPT="$SCRIPT_DIR/ctp_session_soak.py"
elif [[ -f "$ROOT/scripts/ctp_session_soak.py" ]]; then
    SOAK_SCRIPT="$ROOT/scripts/ctp_session_soak.py"
else
    SOAK_SCRIPT="$ROOT/bin/ctp_session_soak.py"
fi
TQSDK_HOME="${TQSDK_HOME:-/home/hnlcf/Applications/tqsdk}"
OUT_DIR="${TQSDK_SOAK_OUT_DIR:-$TQSDK_HOME/logs/live_soak}"
mkdir -p "$OUT_DIR"
STAMP="$(date +%Y%m%d_%H%M%S)"
exec python3 "$SOAK_SCRIPT" \
    --node-url "${TQSDK_NODE_URL:-http://127.0.0.1:18081}" \
    --accounts "${TQSDK_SOAK_ACCOUNTS:-default}" \
    --duration "${TQSDK_SOAK_DURATION:-604800}" \
    --interval "${TQSDK_SOAK_INTERVAL:-5}" \
    --startup-timeout "${TQSDK_SOAK_STARTUP_TIMEOUT:-900}" \
    --out "$OUT_DIR/ctp_session_${STAMP}.jsonl"
