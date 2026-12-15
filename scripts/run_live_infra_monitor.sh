#!/usr/bin/env bash
# Once-per-minute health/metrics/certificate/disk snapshot and transition
# alerting for the manager-mode deployment. Read-only against node/archive;
# writes local JSONL and calls tqsdk_alert.py (dedup/escalation aware).
set -Eeuo pipefail
TQSDK_HOME="${TQSDK_HOME:-/home/hnlcf/Applications/tqsdk}"
OUT_DIR="${TQSDK_INFRA_OUT_DIR:-$TQSDK_HOME/logs/live_infra}"
mkdir -p "$OUT_DIR" "$TQSDK_HOME/logs"
NODE_URL="${TQSDK_NODE_URL:-http://127.0.0.1:18081}"
ARCHIVE_URL="${TQSDK_ARCHIVE_URL:-http://127.0.0.1:18093}"
INTERVAL="${TQSDK_INFRA_INTERVAL:-60}"
DISK_WARN_PERCENT="${TQSDK_DISK_WARN_PERCENT:-85}"
LOGS_WARN_MB="${TQSDK_LOGS_WARN_MB:-2048}"
CERT_WARN_DAYS="${TQSDK_CERT_WARN_DAYS:-30}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ALERT_SCRIPT="${TQSDK_ALERT_SCRIPT:-$SCRIPT_DIR/tqsdk_alert.py}"
if [[ ! -f "$ALERT_SCRIPT" && -f "$TQSDK_HOME/bin/tqsdk_alert.py" ]]; then
    ALERT_SCRIPT="$TQSDK_HOME/bin/tqsdk_alert.py"
fi
CERT_SCRIPT="${TQSDK_CERT_SCRIPT:-$SCRIPT_DIR/tqsdk_cert_status.py}"
if [[ ! -f "$CERT_SCRIPT" && -f "$TQSDK_HOME/bin/tqsdk_cert_status.py" ]]; then
    CERT_SCRIPT="$TQSDK_HOME/bin/tqsdk_cert_status.py"
fi

emit_alert() {
    local source="$1" severity="$2" message="$3" details="${4:-{}}"
    if [[ -f "$ALERT_SCRIPT" ]]; then
        python3 "$ALERT_SCRIPT" --home "$TQSDK_HOME" --source "$source" \
            --severity "$severity" --message "$message" --details "$details" \
            >/dev/null 2>&1 || true
    fi
}

prev_node_state=""
prev_archive_state=""
prev_agent_state=""
prev_tick_state=""
prev_smoke_bad=""
prev_cert_bad=""
prev_disk_bad=""
prev_logs_bad=""
while :; do
    ts="$(date -Is)"
    ready="$(curl -sS -m 3 "$NODE_URL/readyz" 2>/dev/null || echo '{}')"
    metrics="$(curl -sS -m 3 "$NODE_URL/metrics" 2>/dev/null | jq -c '{ready,md_connected:.md.connected,td_connected:.td.connected,td_phase:.td.phase,md_dup:.md.metrics.ipc.md_duplicates,td_dup:.td.metrics.ipc.td_duplicates,md_gaps:.md.metrics.ipc.md_gaps,td_gaps:.td.metrics.ipc.td_gaps,md_frames:.md.metrics.ipc.md_frames,td_frames:.td.metrics.ipc.td_frames,ws_clients:.ws.clients,ws_dropped:.ws.dropped_total,ws_queued_bytes:.ws.queued_bytes,auth_requests:.gateway.process["auth.requests"],auth_errors:.gateway.process["auth.errors"]}' 2>/dev/null || echo '{}')"
    archive="$(curl -sS -m 3 "$ARCHIVE_URL/healthz" 2>/dev/null || echo '{}')"
    archive_status="$(curl -sS -m 5 "$ARCHIVE_URL/v1/status" 2>/dev/null | jq -c '{ok,schema_version,kline_rows,kline_series}' 2>/dev/null || echo '{}')"
    tick="$(curl -sS -m 3 "$ARCHIVE_URL/v1/services/tick" 2>/dev/null || echo '{}')"

    if [[ -f "$CERT_SCRIPT" ]]; then
        certificates="$(python3 "$CERT_SCRIPT" --home "$TQSDK_HOME" --warn-days "$CERT_WARN_DAYS" 2>/dev/null || echo '{"ok":true,"certs":[],"expiring":[],"expired":[]}')"
    else
        certificates='{"ok":true,"certs":[],"expiring":[],"expired":[]}'
    fi

    disk_percent="$(df -P "$TQSDK_HOME" 2>/dev/null | awk 'NR==2 {gsub("%","",$5); print $5}' || echo 0)"
    disk_percent="${disk_percent:-0}"
    logs_mb="$(du -sm "$TQSDK_HOME/logs" 2>/dev/null | awk '{print $1}' || echo 0)"
    logs_mb="${logs_mb:-0}"
    disk="$(jq -cn --argjson percent "${disk_percent:-0}" \
        --argjson logs_mb "${logs_mb:-0}" --arg path "$TQSDK_HOME" \
        '{percent:$percent,path:$path,logs_mb:$logs_mb}')"

    agent_active="n/a"
    if systemctl --user list-unit-files --no-legend tqsdk-agent.service 2>/dev/null | grep -q '^tqsdk-agent.service[[:space:]]'; then
        if systemctl --user is-active --quiet tqsdk-agent.service 2>/dev/null; then
            agent_active="active"
        else
            agent_active="inactive"
        fi
    fi
    agent_json="$(jq -cn --arg state "$agent_active" '{state:$state}')"

    smoke_file="$(ls -t "$TQSDK_HOME"/logs/manager_local_smoke/manager_local_smoke_*.json 2>/dev/null | head -1 || true)"
    smoke_json='{}'
    smoke_bad=""
    if [[ -n "$smoke_file" && -f "$smoke_file" ]]; then
        smoke_fail="$(jq -r '.report.summary.FAIL // 0' "$smoke_file" 2>/dev/null || echo 0)"
        smoke_pass="$(jq -r '.report.summary.PASS // 0' "$smoke_file" 2>/dev/null || echo 0)"
        smoke_ts="$(jq -r '.report.finished_at // .report.started_at // ""' "$smoke_file" 2>/dev/null || echo "")"
        smoke_json="$(jq -cn --arg file "$smoke_file" --argjson pass "${smoke_pass:-0}" --argjson fail "${smoke_fail:-0}" --arg ts "$smoke_ts" '{file:$file,pass:$pass,fail:$fail,finished_at:$ts}')"
        if [[ "${smoke_fail:-0}" != "0" ]]; then
            smoke_bad="$smoke_file"
        fi
    fi

    row="$(jq -cn --arg ts "$ts" --argjson ready "$ready" --argjson metrics "$metrics" \
        --argjson archive "$archive" --argjson archive_status "$archive_status" --argjson tick "$tick" \
        --argjson agent "$agent_json" --argjson smoke "$smoke_json" \
        --argjson certificates "$certificates" --argjson disk "$disk" \
        '{ts:$ts,readyz:$ready,metrics:$metrics,archive:$archive,archive_status:$archive_status,tick:$tick,agent:$agent,smoke:$smoke,certificates:$certificates,disk:$disk}')"
    printf '%s\n' "$row" >> "$OUT_DIR/infra_$(date +%Y%m%d).jsonl"

    # Transition alerts: avoid alerting on every loop iteration.
    node_ready="$(printf '%s' "$ready" | jq -r '(.ready == true) or ((.td.expected_disconnect // false) == true)' 2>/dev/null || echo false)"
    if [[ "$node_ready" != "true" ]]; then
        if [[ "$prev_node_state" != "down" ]]; then
            emit_alert "node" "error" "node is not ready" "$(printf '%s' "$ready" | jq -c '{ready,td,md}' 2>/dev/null || echo '{}')"
        fi
        prev_node_state="down"
    else
        if [[ "$prev_node_state" == "down" ]]; then
            emit_alert "node" "info" "node recovered" "$(printf '%s' "$ready" | jq -c '{ready,td,md}' 2>/dev/null || echo '{}')"
        fi
        prev_node_state="up"
    fi

    archive_ok="$(printf '%s' "$archive" | jq -r '.ok == true' 2>/dev/null || echo false)"
    if [[ "$archive_ok" != "true" ]]; then
        if [[ "$prev_archive_state" != "down" ]]; then
            emit_alert "archive" "error" "archive health check failed" "$archive"
        fi
        prev_archive_state="down"
    else
        if [[ "$prev_archive_state" == "down" ]]; then
            emit_alert "archive" "info" "archive recovered" "$archive"
        fi
        prev_archive_state="up"
    fi

    if [[ "$agent_active" == "inactive" ]]; then
        if [[ "$prev_agent_state" != "down" ]]; then
            emit_alert "agent" "error" "tqsdk-agent service is inactive" '{}'
        fi
        prev_agent_state="down"
    elif [[ "$agent_active" == "active" ]]; then
        if [[ "$prev_agent_state" == "down" ]]; then
            emit_alert "agent" "info" "tqsdk-agent service recovered" '{}'
        fi
        prev_agent_state="up"
    fi

    tick_enabled="$(printf '%s' "$tick" | jq -r '.enabled == true' 2>/dev/null || echo false)"
    tick_running="$(printf '%s' "$tick" | jq -r '.running == true' 2>/dev/null || echo false)"
    if [[ "$tick_enabled" == "true" && "$tick_running" != "true" ]]; then
        if [[ "$prev_tick_state" != "down" ]]; then
            emit_alert "archive_tick" "error" "archive tick collector is not running" "$tick"
        fi
        prev_tick_state="down"
    elif [[ "$tick_enabled" == "true" && "$prev_tick_state" == "down" ]]; then
        emit_alert "archive_tick" "info" "archive tick collector recovered" "$tick"
        prev_tick_state="up"
    fi

    if [[ -n "$smoke_bad" && "$smoke_bad" != "$prev_smoke_bad" ]]; then
        emit_alert "manager_smoke" "error" "manager local smoke report contains failures" \
            "$(jq -cn --arg file "$smoke_bad" --argjson fail "${smoke_fail:-0}" '{file:$file,fail:$fail}')"
    fi
    prev_smoke_bad="$smoke_bad"

    cert_bad="$(printf '%s' "$certificates" | jq -r '((.expired // []) + (.expiring // [])) | map(.path + ":" + (.status // "")) | sort | join(",")' 2>/dev/null || echo '')"
    if [[ -n "$cert_bad" ]]; then
        # Let tqsdk_alert.py deduplicate and escalate persistent certificate
        # warnings instead of only alerting once on the first transition.
        emit_alert "certificate" "error" "TLS certificate expiring or expired" \
            "$(printf '%s' "$certificates" | jq -c '{warn_days,expiring,expired,errors}' 2>/dev/null || echo '{}')"
        prev_cert_bad="$cert_bad"
    elif [[ -n "$prev_cert_bad" ]]; then
        emit_alert "certificate" "info" "TLS certificates recovered" "$(printf '%s' "$certificates" | jq -c '{ok,warn_days,certs:(.certs|length)}' 2>/dev/null || echo '{}')"
        prev_cert_bad=""
    fi

    if (( disk_percent >= DISK_WARN_PERCENT )); then
        emit_alert "disk" "error" "filesystem usage exceeds threshold" \
            "$(jq -cn --argjson percent "$disk_percent" --argjson threshold "$DISK_WARN_PERCENT" --arg path "$TQSDK_HOME" '{percent:$percent,threshold:$threshold,path:$path}')"
        prev_disk_bad="1"
    elif [[ -n "$prev_disk_bad" ]]; then
        emit_alert "disk" "info" "filesystem usage recovered" \
            "$(jq -cn --argjson percent "$disk_percent" --argjson threshold "$DISK_WARN_PERCENT" --arg path "$TQSDK_HOME" '{percent:$percent,threshold:$threshold,path:$path}')"
        prev_disk_bad=""
    fi

    if (( logs_mb >= LOGS_WARN_MB )); then
        emit_alert "logs" "error" "logs directory size exceeds threshold" \
            "$(jq -cn --argjson logs_mb "$logs_mb" --argjson threshold "$LOGS_WARN_MB" --arg path "$TQSDK_HOME/logs" '{logs_mb:$logs_mb,threshold:$threshold,path:$path}')"
        prev_logs_bad="1"
    elif [[ -n "$prev_logs_bad" ]]; then
        emit_alert "logs" "info" "logs directory size recovered" \
            "$(jq -cn --argjson logs_mb "$logs_mb" --argjson threshold "$LOGS_WARN_MB" --arg path "$TQSDK_HOME/logs" '{logs_mb:$logs_mb,threshold:$threshold,path:$path}')"
        prev_logs_bad=""
    fi

    sleep "$INTERVAL"
done
