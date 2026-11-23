#!/usr/bin/env bash
# Shared helpers for archive maintenance scripts.
# The archive daemon is the only DuckDB writer; scripts submit jobs through
# tqsdk-archive-cli and poll their status.

archive_cli_find() {
    local root="$1"
    local candidate="${TQSDK_ARCHIVE_CLI_BIN:-}"
    if [[ -z "$candidate" ]]; then
        if [[ -x "$root/build-archive-release/tqsdk-archive-cli" ]]; then
            candidate="$root/build-archive-release/tqsdk-archive-cli"
        elif [[ -x "$root/build/tqsdk-archive-cli" ]]; then
            candidate="$root/build/tqsdk-archive-cli"
        elif [[ -x /opt/tqsdk-cpp/bin/tqsdk-archive-cli ]]; then
            candidate="/opt/tqsdk-cpp/bin/tqsdk-archive-cli"
        else
            candidate="$(command -v tqsdk-archive-cli || true)"
        fi
    fi
    if [[ -z "$candidate" || ! -x "$candidate" ]]; then
        echo "找不到 tqsdk-archive-cli 二进制" >&2
        return 1
    fi
    printf '%s\n' "$candidate"
}

archive_cli_ensure_daemon() {
    local cli="$1"
    local config="$2"
    local mode="$3" # all|priority
    shift 3 || true
    if "$cli" -c "$config" status >/dev/null 2>&1; then
        return 0
    fi
    local args=(--all)
    if [[ "$mode" == "priority" ]]; then
        args+=(--priority)
    fi
    args+=(--skip-initial-update)
    args+=(--update-interval-seconds "${TQSDK_ARCHIVE_UPDATE_INTERVAL_SECONDS:-0}")
    args+=(--workers "${TQSDK_ARCHIVE_WORKERS:-1}")
    for period in ${TQSDK_ARCHIVE_SKIP_PERIODS:-}; do
        args+=(--skip-period "$period")
    done
    echo "[archive] daemon not running; starting with ${args[*]}" >&2
    "$cli" -c "$config" start "${args[@]}"
}

archive_cli_submit_and_wait() {
    local cli="$1"
    local config="$2"
    shift 2
    local response id state
    response="$("$cli" -c "$config" "$@")" || return $?
    printf '%s\n' "$response" >&2
    id="$(printf '%s\n' "$response" | jq -r '.id // empty' 2>/dev/null || true)"
    if [[ -z "$id" ]]; then
        echo "[archive] job submit did not return id" >&2
        return 1
    fi
    echo "[archive] waiting for $id" >&2
    while true; do
        state="$("$cli" -c "$config" job get "$id" | jq -r '.job.state // empty' 2>/dev/null || true)"
        case "$state" in
            succeeded)
                "$cli" -c "$config" job get "$id" | jq -c '.job.result // {}' >&2
                return 0
                ;;
            failed|cancelled)
                "$cli" -c "$config" job get "$id" | jq -c '.job' >&2
                return 1
                ;;
            queued|running|"")
                sleep "${TQSDK_ARCHIVE_JOB_POLL_SECONDS:-10}"
                ;;
            *)
                echo "[archive] unexpected job state: $state" >&2
                return 1
                ;;
        esac
    done
}

archive_cli_skip_args() {
    local -n out=$1
    out=()
    for period in ${TQSDK_ARCHIVE_SKIP_PERIODS:-}; do
        out+=(--skip-period "$period")
    done
}
