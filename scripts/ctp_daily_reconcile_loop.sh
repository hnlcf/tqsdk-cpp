#!/usr/bin/env bash
# Periodically snapshot account/positions/orders/trades for the CTP soak.
# Safe to run alongside ctp_session_soak.py: this script is read-only.
set -Eeuo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
if [[ -f "$SCRIPT_DIR/ctp_daily_reconcile.py" ]]; then
    RECONCILE_SCRIPT="$SCRIPT_DIR/ctp_daily_reconcile.py"
else
    RECONCILE_SCRIPT="$ROOT/scripts/ctp_daily_reconcile.py"
fi
OUT_DIR="${TQSDK_RECONCILE_OUT_DIR:-$ROOT/artifacts/ctp_reconcile_045}"
NODE_URL="${TQSDK_RECONCILE_NODE_URL:-http://127.0.0.1:18081}"
ACCOUNTS="${TQSDK_RECONCILE_ACCOUNTS:-default}"
INTERVAL="${TQSDK_RECONCILE_INTERVAL:-86400}"
mkdir -p "$OUT_DIR"
exec 9>"$OUT_DIR/.loop.lock"
flock -n 9 || { echo "another reconcile loop owns $OUT_DIR" >&2; exit 2; }
while :; do
    echo "[$(date -Is)] reconcile $NODE_URL"
    python3 "$RECONCILE_SCRIPT" \
        --node-url "$NODE_URL" --accounts "$ACCOUNTS" --out-dir "$OUT_DIR" || true
    sleep "$INTERVAL"
done
