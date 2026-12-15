#!/usr/bin/env bash
# Run tick parquet compaction through the archive daemon and wait for the
# submitted compact_ticks job to reach a terminal state.
#
# Environment overrides:
#   TQSDK_HOME                    deployment root (default /home/hnlcf/Applications/tqsdk)
#   TQSDK_COMPACT_TIMEOUT_SECONDS total wait timeout (default 1800)
#   TQSDK_COMPACT_POLL_SECONDS    poll interval (default 5)
set -Eeuo pipefail

HOME_DIR="${TQSDK_HOME:-/home/hnlcf/Applications/tqsdk}"
CLI="${HOME_DIR}/bin/tqsdk-archive-cli"
CONFIG="${HOME_DIR}/config/archive.toml"
TIMEOUT="${TQSDK_COMPACT_TIMEOUT_SECONDS:-1800}"
POLL="${TQSDK_COMPACT_POLL_SECONDS:-5}"
RESULT_FILE="${HOME_DIR}/logs/archive_compact/last-run.json"

[[ -x "$CLI" ]] || { echo "missing archive cli: $CLI" >&2; exit 1; }
[[ -f "$CONFIG" ]] || { echo "missing archive config: $CONFIG" >&2; exit 1; }

mkdir -p "$(dirname "$RESULT_FILE")"

write_result() {
    local payload="$1"
    local temp="${RESULT_FILE}.tmp.$$"
    printf '%s\n' "$payload" > "$temp"
    chmod 0644 "$temp"
    mv -f "$temp" "$RESULT_FILE"
}

submit="$("$CLI" -c "$CONFIG" compact)"
job_id="$(printf '%s' "$submit" | jq -r '.id // empty')"
if [[ -z "$job_id" ]]; then
    write_result "$(jq -n --arg error "archive compact submit returned no job id" --arg output "$submit" \
        '{ok: false, error: $error, output: $output}')"
    echo "archive compact submit failed: $submit" >&2
    exit 1
fi

deadline=$((SECONDS + TIMEOUT))
while :; do
    job_json="$("$CLI" -c "$CONFIG" job get "$job_id")"
    state="$(printf '%s' "$job_json" | jq -r '.state // empty')"
    case "$state" in
        done)
            write_result "$(printf '%s' "$job_json" | jq --arg id "$job_id" \
                '{ok: true, job_id: $id, state, kind, message, updated_ns}')"
            printf '%s\n' "$job_json"
            exit 0
            ;;
        failed|cancelled|interrupted)
            write_result "$(printf '%s' "$job_json" | jq --arg id "$job_id" \
                '{ok: false, job_id: $id, state, kind, message, updated_ns}')"
            echo "archive compact job $job_id ended in $state: $job_json" >&2
            exit 1
            ;;
        queued|running|"")
            ;;
        *)
            write_result "$(jq -n --arg id "$job_id" --arg state "$state" \
                '{ok: false, job_id: $id, state: $state, error: "unknown job state"}')"
            echo "archive compact job $job_id unknown state: $state" >&2
            exit 1
            ;;
    esac
    if (( SECONDS >= deadline )); then
        write_result "$(jq -n --arg id "$job_id" --arg state "$state" \
            '{ok: false, job_id: $id, state: $state, error: "timed out waiting for archive compact job"}')"
        echo "archive compact job $job_id timed out after ${TIMEOUT}s" >&2
        exit 1
    fi
    sleep "$POLL"
done
