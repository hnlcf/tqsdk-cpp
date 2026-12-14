#!/usr/bin/env bash
# Lightweight once-per-minute health/metrics snapshot for multi-day stability.
set -Eeuo pipefail
TQSDK_HOME="${TQSDK_HOME:-/home/hnlcf/Applications/tqsdk}"
OUT_DIR="${TQSDK_INFRA_OUT_DIR:-$TQSDK_HOME/logs/live_infra}"
mkdir -p "$OUT_DIR"
NODE_URL="${TQSDK_NODE_URL:-http://127.0.0.1:18081}"
ARCHIVE_URL="${TQSDK_ARCHIVE_URL:-http://127.0.0.1:18093}"
INTERVAL="${TQSDK_INFRA_INTERVAL:-60}"
while :; do
    ts="$(date -Is)"
    ready="$(curl -sS -m 3 "$NODE_URL/readyz" 2>/dev/null || echo '{}')"
    metrics="$(curl -sS -m 3 "$NODE_URL/metrics" 2>/dev/null | jq -c '{ready,md_connected:.md.connected,td_connected:.td.connected,td_phase:.td.phase,md_dup:.md.metrics.ipc.md_duplicates,td_dup:.td.metrics.ipc.td_duplicates,md_gaps:.md.metrics.ipc.md_gaps,td_gaps:.td.metrics.ipc.td_gaps,md_frames:.md.metrics.ipc.md_frames,td_frames:.td.metrics.ipc.td_frames,ws_clients:.ws.clients,ws_dropped:.ws.dropped_total,ws_queued_bytes:.ws.queued_bytes,auth_requests:.gateway.process["auth.requests"],auth_errors:.gateway.process["auth.errors"]}' 2>/dev/null || echo '{}')"
    archive="$(curl -sS -m 3 "$ARCHIVE_URL/healthz" 2>/dev/null || echo '{}')"
    archive_status="$(curl -sS -m 5 "$ARCHIVE_URL/v1/status" 2>/dev/null | jq -c '{ok,schema_version,kline_rows,kline_series}' 2>/dev/null || echo '{}')"
    tick="$(curl -sS -m 3 "$ARCHIVE_URL/v1/services/tick" 2>/dev/null || echo '{}')"
    printf '{"ts":"%s","readyz":%s,"metrics":%s,"archive":%s,"archive_status":%s,"tick":%s}\n' \
        "$ts" "$ready" "$metrics" "$archive" "$archive_status" "$tick" \
        >> "$OUT_DIR/infra_$(date +%Y%m%d).jsonl"
    sleep "$INTERVAL"
done
