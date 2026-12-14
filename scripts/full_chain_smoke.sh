#!/usr/bin/env bash
#
# Full-chain smoke test for the locally deployed backend.
# It intentionally restarts gateway + node first so the test covers a cold
# gateway/node IPC handshake, catalog load, REST quote, archive and tick state.
set -Eeuo pipefail

ROOT="${TQSDK_HOME:-/home/hnlcf/Applications/tqsdk}"
BASE_URL="${TQSDK_NODE_URL:-http://127.0.0.1:18081}"
ARCHIVE_URL="${TQSDK_ARCHIVE_URL:-http://127.0.0.1:18093}"
SYMBOL="${TQSDK_TEST_SYMBOL:-SHFE.rb2701}"
MD_KIND="${TQSDK_MD_KIND:-ctp}"
LOG_DIR="$ROOT/logs"
STAMP="$(date +%Y%m%d-%H%M%S)"
LOG="$LOG_DIR/full-chain-$STAMP.log"
REPORT="$LOG_DIR/full-chain-$STAMP.json"
mkdir -p "$LOG_DIR"
exec > >(tee -a "$LOG") 2>&1

fail() {
    echo "FAIL: $*" >&2
    exit 1
}

json() {
    local url="$1"
    curl -fsS --max-time 10 "$url"
}

echo "== full-chain smoke test =="
date -Is
echo "root=$ROOT symbol=$SYMBOL"

echo "-- set gateway md kind=$MD_KIND --"
sed -i "/^\[md\]/,/^\[/ s/^kind *=.*/kind = \"$MD_KIND\"/" "$ROOT/config/gw.toml"
grep -A2 '^\[md\]' "$ROOT/config/gw.toml"

echo "-- restart gateway/node for cold IPC handshake --"
systemctl --user restart tqsdk-gw.service
sleep 2
systemctl --user restart tqsdk-node.service

ready_body=""
ready_code=""
for _ in $(seq 1 180); do
    response="$(curl -sS --max-time 5 -w '\n%{http_code}' "$BASE_URL/readyz" 2>/dev/null || true)"
    ready_code="${response##*$'\n'}"
    ready_body="${response%$'\n'*}"
    if [[ "$ready_code" == 200 ]] \
        && jq -e '.ready == true' >/dev/null 2>&1 <<<"$ready_body"; then
        break
    fi
    sleep 1
done
jq -e '.ready == true' >/dev/null 2>&1 <<<"$ready_body" \
    || fail "node not ready: http=$ready_code body=${ready_body:-<no response>}"
ready="$ready_body"
echo "ready: $ready"

echo "-- catalog --"
catalog="$(json "$BASE_URL/catalog/status")"
jq -e '.loaded == true and .instruments > 0' >/dev/null <<<"$catalog" || fail "catalog not loaded: $catalog"
echo "catalog: $catalog"

echo "-- quote $SYMBOL --"
quote="$(json "$BASE_URL/quote/$SYMBOL")"
jq -e '.instrument_id == "'"$SYMBOL"'"' >/dev/null <<<"$quote" || fail "quote failed: $quote"
echo "quote: $(jq -c '{instrument_id,last_price,bid_price1,ask_price1,datetime}' <<<"$quote")"

echo "-- archive health/status --"
health="$(json "$ARCHIVE_URL/healthz")"
jq -e '.ok == true' >/dev/null <<<"$health" || fail "archive health failed: $health"
status="$(json "$ARCHIVE_URL/v1/status")"
jq -e '.ok == true' >/dev/null <<<"$status" || fail "archive status failed: $status"
echo "archive: $status"
tick="$(json "$ARCHIVE_URL/v1/services/tick")"
echo "tick: $tick"

echo "-- recent gateway/node errors --"
errors="$(journalctl --user -u tqsdk-gw.service -u tqsdk-node.service \
    --since '2 minutes ago' --no-pager 2>/dev/null \
    | grep -Ei 'frame payload too large|panicked|segmentation|SIGSEGV' || true)"
if [[ -n "$errors" ]]; then
    echo "$errors"
    fail "gateway/node error signatures present"
fi

cat >"$REPORT" <<EOF
{
  "timestamp": "$(date -Is)",
  "symbol": "$SYMBOL",
  "ready": $ready,
  "catalog": $catalog,
  "quote": $quote,
  "archive_health": $health,
  "archive_status": $status,
  "tick": $tick
}
EOF

echo "PASS"
echo "report=$REPORT"
echo "log=$LOG"
