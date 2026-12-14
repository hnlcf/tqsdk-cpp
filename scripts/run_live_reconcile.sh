#!/usr/bin/env bash
# Periodic read-only account/position/order/trade reconciliation snapshots.
set -Eeuo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
if [[ -f "$SCRIPT_DIR/ctp_daily_reconcile_loop.sh" ]]; then
    LOOP_SCRIPT="$SCRIPT_DIR/ctp_daily_reconcile_loop.sh"
else
    LOOP_SCRIPT="$ROOT/scripts/ctp_daily_reconcile_loop.sh"
fi
TQSDK_HOME="${TQSDK_HOME:-/home/hnlcf/Applications/tqsdk}"
export TQSDK_RECONCILE_OUT_DIR="${TQSDK_RECONCILE_OUT_DIR:-$TQSDK_HOME/logs/live_reconcile}"
export TQSDK_RECONCILE_INTERVAL="${TQSDK_RECONCILE_INTERVAL:-900}"
export TQSDK_RECONCILE_ACCOUNTS="${TQSDK_RECONCILE_ACCOUNTS:-default}"
export TQSDK_RECONCILE_NODE_URL="${TQSDK_RECONCILE_NODE_URL:-http://127.0.0.1:18081}"
mkdir -p "$TQSDK_RECONCILE_OUT_DIR"
exec "$LOOP_SCRIPT"
