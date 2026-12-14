#!/usr/bin/env bash
#
# Full-chain smoke test for a manager-mode tqsdk deployment.
# Read-only by default. Set TQSDK_SMOKE_RESTART=1 to restart agent/node/archive
# first for a cold reconnect check.
set -Eeuo pipefail

ROOT="${TQSDK_HOME:-/home/hnlcf/Applications/tqsdk}"
BASE_URL="${TQSDK_NODE_URL:-http://127.0.0.1:18081}"
ARCHIVE_URL="${TQSDK_ARCHIVE_URL:-http://127.0.0.1:18093}"
SYMBOL="${TQSDK_TEST_SYMBOL:-SHFE.rb2701}"
ACCOUNT="${TQSDK_SMOKE_ACCOUNT:-default}"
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

echo "== full-chain smoke test (manager mode) =="
date -Is
echo "root=$ROOT symbol=$SYMBOL account=$ACCOUNT"

if [[ "${TQSDK_SMOKE_RESTART:-0}" == "1" ]]; then
    echo "-- restart agent/node/archive for cold reconnect --"
    systemctl --user restart tqsdk-agent.service tqsdk-node.service tqsdk-archived.service
fi

if systemctl --user list-unit-files --no-legend tqsdk-agent.service 2>/dev/null | grep -q '^tqsdk-agent.service[[:space:]]'; then
    systemctl --user is-active --quiet tqsdk-agent.service || fail "tqsdk-agent.service is not active"
fi
if systemctl --user list-unit-files --no-legend tqsdk-gw.service 2>/dev/null | grep -q '^tqsdk-gw.service[[:space:]]'; then
    if systemctl --user is-active --quiet tqsdk-gw.service 2>/dev/null; then
        fail "legacy tqsdk-gw.service must be inactive in manager mode"
    fi
fi

ready_body=""
ready_code=""
for _ in $(seq 1 180); do
    response="$(curl -sS --max-time 5 -w '\n%{http_code}' "$BASE_URL/readyz?account=$ACCOUNT" 2>/dev/null || true)"
    ready_code="${response##*$'\n'}"
    ready_body="${response%$'\n'*}"
    if [[ "$ready_code" == 200 ]] \
        && jq -e '.ready == true' >/dev/null 2>&1 <<<"$ready_body"; then
        break
    fi
    sleep 1
done
jq -e '.ready == true' >/dev/null 2>&1 <<<"$ready_body" \
    || fail "account $ACCOUNT not ready: http=$ready_code body=${ready_body:-<no response>}"
ready="$ready_body"
echo "ready: $ready"

echo "-- catalog --"
catalog="$(json "$BASE_URL/catalog/status")"
jq -e '.loaded == true and .instruments > 0' >/dev/null <<<"$catalog" || fail "catalog not loaded: $catalog"
echo "catalog: $catalog"

echo "-- quote $SYMBOL --"
quote="$(json "$BASE_URL/quote/$SYMBOL?account=$ACCOUNT")"
jq -e '.instrument_id == "'"$SYMBOL"'"' >/dev/null <<<"$quote" || fail "quote failed: $quote"
echo "quote: $(jq -c '{instrument_id,last_price,bid_price1,ask_price1,datetime}' <<<"$quote")"

echo "-- accounts --"
accounts="$(json "$BASE_URL/accounts?account=$ACCOUNT")"
jq -e '.accounts | length > 0' >/dev/null <<<"$accounts" || fail "accounts failed: $accounts"
echo "accounts: $(jq -c '{default,ids:[.accounts[].account_id]}' <<<"$accounts")"

echo "-- admin manager status --"
admin_summary="$(python3 - "$ROOT/config/node.toml" <<'PY'
import json, sys, tomllib, urllib.request
path = sys.argv[1]
data = tomllib.load(open(path, "rb"))
admin = data.get("admin", {})
bind = admin.get("bind", "127.0.0.1")
if bind in ("0.0.0.0", "::", "[::]"):
    bind = "127.0.0.1"
token = admin.get("token", "")
token_file = str(admin.get("token_file", "")).strip()
if token_file:
    from pathlib import Path
    p = Path(token_file)
    if not p.is_absolute():
        p = Path(path).parent / p
    token = p.read_text().strip()
url = f"http://{bind}:{admin.get('port', 18084)}/admin/status"
req = urllib.request.Request(url, headers={"x-tqsdk-admin-token": token})
with urllib.request.urlopen(req, timeout=5) as resp:
    body = json.loads(resp.read())
print(json.dumps({k: body.get(k) for k in ("ok", "controller_id", "primary_account", "shared_md_gateway", "md", "hosts", "gateways", "accounts")}, ensure_ascii=False))
PY
)"
jq -e '.ok == true and .md.ready == true' >/dev/null <<<"$admin_summary" || fail "manager status failed: $admin_summary"
echo "manager: $admin_summary"

echo "-- archive health/status --"
health="$(json "$ARCHIVE_URL/healthz")"
jq -e '.ok == true' >/dev/null <<<"$health" || fail "archive health failed: $health"
status="$(json "$ARCHIVE_URL/v1/status")"
jq -e '.ok == true' >/dev/null <<<"$status" || fail "archive status failed: $status"
echo "archive: $status"
tick="$(json "$ARCHIVE_URL/v1/services/tick")"
jq -e '.running == true or .enabled == false' >/dev/null <<<"$tick" || fail "tick service not running: $tick"
echo "tick: $tick"

echo "-- recent agent/node/archive errors --"
errors="$(journalctl --user -u tqsdk-agent.service -u tqsdk-node.service -u tqsdk-archived.service \
    --since '2 minutes ago' --no-pager 2>/dev/null \
    | grep -Ei 'frame payload too large|panicked|segmentation|SIGSEGV' || true)"
if [[ -n "$errors" ]]; then
    echo "$errors"
    fail "service error signatures present"
fi

cat >"$REPORT" <<EOF
{
  "timestamp": "$(date -Is)",
  "symbol": "$SYMBOL",
  "account": "$ACCOUNT",
  "ready": $ready,
  "catalog": $catalog,
  "quote": $quote,
  "accounts": $accounts,
  "manager": $admin_summary,
  "archive_health": $health,
  "archive_status": $status,
  "tick": $tick
}
EOF

echo "PASS"
echo "report=$REPORT"
echo "log=$LOG"
