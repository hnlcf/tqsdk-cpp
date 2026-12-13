#!/usr/bin/env bash
# Run one real-node smoke test against the TQSDK Board web UI.
#
# This script does NOT inject mock quotes or trading responses. It starts a
# Vite server pointed at an existing node and drives the browser as a user.
# It is read-only by default: layout/column controls and account selection are
# exercised, but no order is submitted.
set -Eeuo pipefail

ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
BOARD_DIR="$ROOT/board"
WEB_DIR="$BOARD_DIR/apps/web"
NODE_URL=${TQSDK_NODE_URL:-http://127.0.0.1:18081}
WEB_PORT=${TQSDK_WEB_ACCEPT_PORT:-5176}
OUT=${TQSDK_UI_OUT:-$ROOT/artifacts/web_ui_live_$(date +%Y%m%d_%H%M%S)}
LOG="$OUT/vite.log"
mkdir -p "$OUT"

NODE_HTTP=$(curl -sS -m 3 -o /dev/null -w '%{http_code}' "$NODE_URL/readyz" 2>/dev/null || true)
if [ "$NODE_HTTP" = "000" ]; then
    echo "node is unreachable: $NODE_URL/readyz" >&2
    exit 2
fi
if curl -fsS -m 1 "http://127.0.0.1:$WEB_PORT" >/dev/null 2>&1; then
    echo "web acceptance port $WEB_PORT is already in use; refusing to reuse an unknown Vite proxy" >&2
    exit 4
fi

VITE_PID=""
cleanup() {
    if [[ -n "$VITE_PID" ]]; then
        kill -- -"$VITE_PID" 2>/dev/null || kill "$VITE_PID" 2>/dev/null || true
        wait "$VITE_PID" 2>/dev/null || true
    fi
}
trap cleanup EXIT INT TERM

cd "$BOARD_DIR"
setsid env VITE_PROXY_TARGET="$NODE_URL" \
    pnpm --dir "$WEB_DIR" dev --host 127.0.0.1 --port "$WEB_PORT" --strictPort >"$LOG" 2>&1 &
VITE_PID=$!

for _ in $(seq 1 60); do
    if curl -fsS -m 2 "http://127.0.0.1:$WEB_PORT" >/dev/null 2>&1; then
        break
    fi
    sleep 0.5
done
if ! kill -0 "$VITE_PID" 2>/dev/null; then
    echo "vite process exited; see $LOG" >&2
    exit 3
fi
if ! curl -fsS -m 2 "http://127.0.0.1:$WEB_PORT" >/dev/null 2>&1; then
    echo "vite did not start; see $LOG" >&2
    exit 3
fi

cd "$BOARD_DIR"
TQSDK_WEB_URL="http://127.0.0.1:$WEB_PORT" \
TQSDK_UI_OUT="$OUT" \
    node scripts/live-ui-check.mjs

echo "live UI acceptance artifact: $OUT"
