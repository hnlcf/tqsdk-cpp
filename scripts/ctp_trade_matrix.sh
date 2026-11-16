#!/usr/bin/env bash
# CTP/SimNow trade-offset matrix.
#
# Requires a running node connected to a SimNow account:
#   NODE_URL=http://127.0.0.1:18083 \
#   SYMBOL=DCE.v2701 \
#   ./scripts/ctp_trade_matrix.sh
#
# Every scenario uses a far-from-market limit order and cancels it.  It does
# not use market orders and does not intentionally fill positions.
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/.." && pwd)
NODE_URL=${NODE_URL:-http://127.0.0.1:18083}
SYMBOL=${SYMBOL:-DCE.v2701}
DIRECTION=${DIRECTION:-BUY}
REPORT_DIR=${REPORT_DIR:-"$ROOT/artifacts/ctp_matrix"}
OFFSETS=${OFFSETS:-"OPEN CLOSE CLOSETODAY CLOSEYESTERDAY"}

mkdir -p "$REPORT_DIR"
phase=$(curl -fsS -m 3 "$NODE_URL/readyz" | python3 -c 'import json,sys; print(json.load(sys.stdin).get("td",{}).get("phase","unknown"))' 2>/dev/null || echo unknown)
if [[ "$phase" != "open" ]]; then
    echo "CTP matrix requires an open trading session (td.phase=$phase)" >&2
    exit 2
fi
status=0
for offset in $OFFSETS; do
    echo "=== CTP matrix: $offset $DIRECTION $SYMBOL ==="
    python3 "$ROOT/scripts/simnow_acceptance.py" \
        --node-url "$NODE_URL" \
        --symbol "$SYMBOL" \
        --direction "$DIRECTION" \
        --offset "$offset" \
        --orders --yes \
        --metrics \
        --no-ws \
        --report-dir "$REPORT_DIR" || status=1
done
echo "CTP trade matrix reports: $REPORT_DIR"
exit "$status"
