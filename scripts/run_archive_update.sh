#!/usr/bin/env bash
# Run the scheduled archive incremental update and derived-period jobs.
#
# Skips without error when another archive job is already active so scheduled
# maintenance never overlaps a manual backfill or derive. Writes the last result
# to logs/archive_update/last-run.json for the ops exporter.
#
# Environment overrides:
#   TQSDK_HOME                           deployment root
#   TQSDK_ARCHIVE_UPDATE_WORKERS         parallel update workers (default 8)
#   TQSDK_ARCHIVE_UPDATE_TIMEOUT_SECONDS total update wait timeout (default 10800)
#   TQSDK_ARCHIVE_DERIVE_TIMEOUT_SECONDS per derive job timeout (default 1800)
#   TQSDK_ARCHIVE_UPDATE_POLL_SECONDS    poll interval (default 5)
#   TQSDK_ARCHIVE_DERIVE                 1 to derive periods after update (default 1)
#   TQSDK_ARCHIVE_DERIVE_PERIODS         space-separated periods (default "10m 1M 3M 12M")
set -Eeuo pipefail

HOME_DIR="${TQSDK_HOME:-/home/hnlcf/Applications/tqsdk}"
CLI="${TQSDK_ARCHIVE_CLI:-${HOME_DIR}/bin/tqsdk-archive-cli}"
CONFIG="${TQSDK_ARCHIVE_CONFIG:-${HOME_DIR}/config/archive.toml}"
RESULT_FILE="${TQSDK_UPDATE_RESULT_FILE:-${HOME_DIR}/logs/archive_update/last-run.json}"
WORKERS="${TQSDK_ARCHIVE_UPDATE_WORKERS:-8}"
TIMEOUT="${TQSDK_ARCHIVE_UPDATE_TIMEOUT_SECONDS:-10800}"
DERIVE_TIMEOUT="${TQSDK_ARCHIVE_DERIVE_TIMEOUT_SECONDS:-1800}"
POLL="${TQSDK_ARCHIVE_UPDATE_POLL_SECONDS:-5}"
DERIVE="${TQSDK_ARCHIVE_DERIVE:-1}"
DERIVE_PERIODS="${TQSDK_ARCHIVE_DERIVE_PERIODS:-10m 1M 3M 12M}"

[[ -x "$CLI" ]] || { echo "missing archive cli: $CLI" >&2; exit 1; }
[[ -f "$CONFIG" ]] || { echo "missing archive config: $CONFIG" >&2; exit 1; }

mkdir -p "$(dirname "$RESULT_FILE")"
LAST_JOB_JSON=""
CURRENT_STEP="startup"

write_result() {
    local payload="$1"
    local temp="${RESULT_FILE}.tmp.$$"
    printf '%s\n' "$payload" > "$temp"
    chmod 0644 "$temp"
    mv -f "$temp" "$RESULT_FILE"
}

fail_result() {
    local error="$1"
    write_result "$(jq -n \
        --arg step "$CURRENT_STEP" \
        --arg error "$error" \
        --argjson job "${LAST_JOB_JSON:-null}" \
        '{ok: false, step: $step, error: $error, job: $job}')"
    echo "archive update failed at ${CURRENT_STEP}: ${error}" >&2
    exit 1
}

active_jobs="$("$CLI" -c "$CONFIG" job list 2>/dev/null | jq -r \
    '[.jobs[] | select(.state == "running" or .state == "queued")] | length' 2>/dev/null || echo 0)"
if [[ "${active_jobs:-0}" != "0" ]]; then
    echo "archive update skipped: ${active_jobs} active archive job(s)"
    exit 0
fi

run_and_wait() {
    local label="$1" timeout="$2"
    shift 2
    local submit job_id deadline job_json state
    if ! submit="$("$CLI" -c "$CONFIG" "$@" 2>&1)"; then
        LAST_JOB_JSON="$(jq -cn --arg output "$submit" '{output: $output}' 2>/dev/null || true)"
        echo "${label} submit failed: ${submit}" >&2
        return 1
    fi
    job_id="$(printf '%s' "$submit" | jq -r '.id // empty' 2>/dev/null || true)"
    if [[ -z "$job_id" ]]; then
        LAST_JOB_JSON="$(jq -cn --arg output "$submit" '{output: $output}')"
        echo "${label} submit returned no job id: ${submit}" >&2
        return 1
    fi
    echo "submitted ${label} job ${job_id}"
    deadline=$((SECONDS + timeout))
    while :; do
        if ! job_json="$("$CLI" -c "$CONFIG" job get "$job_id" 2>&1)"; then
            LAST_JOB_JSON="$(jq -cn --arg id "$job_id" --arg output "$job_json" \
                '{id: $id, output: $output}')"
            echo "${label} job ${job_id} status failed: ${job_json}" >&2
            return 1
        fi
        LAST_JOB_JSON="$job_json"
        state="$(printf '%s' "$job_json" | jq -r '.state // empty' 2>/dev/null || true)"
        case "$state" in
            done)
                echo "${label} job ${job_id} done"
                return 0
                ;;
            failed|cancelled|interrupted)
                echo "${label} job ${job_id} ended in ${state}" >&2
                return 1
                ;;
            queued|running|"")
                ;;
            *)
                echo "${label} job ${job_id} unknown state: ${state}" >&2
                return 1
                ;;
        esac
        if (( SECONDS >= deadline )); then
            "$CLI" -c "$CONFIG" job cancel "$job_id" >/dev/null 2>&1 || true
            echo "${label} job ${job_id} timed out after ${timeout}s" >&2
            return 1
        fi
        sleep "$POLL"
    done
}

CURRENT_STEP="update"
if ! run_and_wait "update" "$TIMEOUT" update --priority --workers "$WORKERS"; then
    fail_result "update job did not complete"
fi
update_json="$LAST_JOB_JSON"

derive_results='[]'
if [[ "$DERIVE" == "1" ]]; then
    symbols=()
    while IFS= read -r symbol; do
        [[ -n "$symbol" ]] && symbols+=(--symbol "$symbol")
    done < <(printf '%s' "$update_json" | jq -r '.params.symbol[]?' 2>/dev/null || true)
    if (( ${#symbols[@]} == 0 )); then
        fail_result "update job did not report symbol list for derive"
    fi
    for period in $DERIVE_PERIODS; do
        CURRENT_STEP="derive-${period}"
        if ! run_and_wait "derive-${period}" "$DERIVE_TIMEOUT" \
            derive --period "$period" "${symbols[@]}"; then
            fail_result "derive ${period} job did not complete"
        fi
        derive_results="$(jq -cn \
            --argjson accumulated "$derive_results" \
            --arg period "$period" \
            --argjson job "$LAST_JOB_JSON" \
            '$accumulated + [{period: $period, job: $job}]')"
    done
fi

CURRENT_STEP="done"
write_result "$(jq -n \
    --argjson update "$update_json" \
    --argjson derives "$derive_results" \
    '{
        ok: true,
        kind: "update_derive",
        updated_ns: (now * 1000000000 | floor),
        update: {
            id: $update.id,
            state: $update.state,
            message: $update.message,
            progress: $update.progress
        },
        derives: [$derives[] | {
            period: .period,
            id: .job.id,
            state: .job.state,
            message: .job.message
        }]
    }')"
echo "archive update completed: $(jq -r '.update.id // "unknown"' "$RESULT_FILE")"
