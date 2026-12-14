#!/usr/bin/env bash
# Periodic read-only account/position/order/trade reconciliation snapshots.
set -Eeuo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TQSDK_HOME="${TQSDK_HOME:-/home/hnlcf/Applications/tqsdk}"
export TQSDK_RECONCILE_OUT_DIR="${TQSDK_RECONCILE_OUT_DIR:-$TQSDK_HOME/logs/live_reconcile}"
export TQSDK_RECONCILE_INTERVAL="${TQSDK_RECONCILE_INTERVAL:-900}"
export TQSDK_RECONCILE_NODE_URL="${TQSDK_RECONCILE_NODE_URL:-http://127.0.0.1:18081}"
mkdir -p "$TQSDK_RECONCILE_OUT_DIR"
exec "$ROOT/scripts/ctp_daily_reconcile_loop.sh"
