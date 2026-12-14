#!/usr/bin/env bash
# Periodic SimNow/CTP acceptance probe against the deployed node.
# Set TQSDK_ACCEPTANCE_ORDERS=1 to include far-from-market limit/cancel tests.
set -Eeuo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TQSDK_HOME="${TQSDK_HOME:-/home/hnlcf/Applications/tqsdk}"
OUT_DIR="${TQSDK_ACCEPTANCE_OUT_DIR:-$TQSDK_HOME/logs/live_acceptance}"
mkdir -p "$OUT_DIR"
args=(
    --node-url "${TQSDK_NODE_URL:-http://127.0.0.1:18081}"
    --symbol "${TQSDK_ACCEPTANCE_SYMBOL:-SHFE.rb2701}"
    --metrics
    --ready-timeout "${TQSDK_ACCEPTANCE_READY_TIMEOUT:-120}"
    --quote-timeout "${TQSDK_ACCEPTANCE_QUOTE_TIMEOUT:-30}"
    --report-dir "$OUT_DIR"
)
if [[ "${TQSDK_ACCEPTANCE_ORDERS:-0}" == "1" ]]; then
    args+=(--orders --yes)
fi
exec python3 "$ROOT/scripts/simnow_acceptance.py" "${args[@]}"
