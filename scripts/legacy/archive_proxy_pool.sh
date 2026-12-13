#!/usr/bin/env bash
#
# Manage the dedicated local sing-box proxy pool used by tqsdk-archived.
# The archive-side proxy switch remains opt-in via [archive.proxy].enabled.
set -Eeuo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIG="${TQSDK_PROXY_POOL_CONFIG:-$HOME/.config/tqsdk/archive_proxy_pool.json}"
PID_FILE="${TQSDK_PROXY_POOL_PID:-$ROOT/run/archive_proxy_pool.pid}"
LOG_FILE="${TQSDK_PROXY_POOL_LOG:-$ROOT/artifacts/archive_proxy_pool.log}"
SING_BOX="${TQSDK_SING_BOX_BIN:-$HOME/.local/share/v2rayN/bin/sing_box/sing-box}"

usage() {
    echo "usage: $0 {start|stop|restart|status|check}" >&2
    exit 2
}

running_pid() {
    if [[ -f "$PID_FILE" ]]; then
        local pid
        pid="$(cat "$PID_FILE" 2>/dev/null || true)"
        if [[ -n "$pid" ]] && kill -0 "$pid" 2>/dev/null; then
            echo "$pid"
            return 0
        fi
    fi
    return 1
}

start_pool() {
    if [[ ! -f "$CONFIG" ]]; then
        echo "missing proxy pool config: $CONFIG" >&2
        echo "run scripts/setup_archive_proxy_pool.py first" >&2
        exit 1
    fi
    if [[ ! -x "$SING_BOX" ]]; then
        echo "missing sing-box binary: $SING_BOX" >&2
        exit 1
    fi
    if pid="$(running_pid)"; then
        echo "proxy pool already running pid=$pid"
        return 0
    fi
    mkdir -p "$(dirname "$PID_FILE")" "$(dirname "$LOG_FILE")"
    setsid nohup "$SING_BOX" run -c "$CONFIG" --disable-color \
        >"$LOG_FILE" 2>&1 < /dev/null &
    echo $! >"$PID_FILE"
    sleep 2
    if ! running_pid >/dev/null; then
        echo "proxy pool failed to start; see $LOG_FILE" >&2
        tail -n 20 "$LOG_FILE" >&2 || true
        exit 1
    fi
    echo "proxy pool started pid=$(cat "$PID_FILE")"
}

stop_pool() {
    if pid="$(running_pid)"; then
        kill "$pid"
        for _ in $(seq 1 20); do
            kill -0 "$pid" 2>/dev/null || break
            sleep 0.1
        done
        if kill -0 "$pid" 2>/dev/null; then
            kill -9 "$pid" 2>/dev/null || true
        fi
        echo "proxy pool stopped pid=$pid"
    else
        echo "proxy pool is not running"
    fi
    rm -f "$PID_FILE"
}

status_pool() {
    if pid="$(running_pid)"; then
        echo "proxy pool running pid=$pid config=$CONFIG"
        ps -p "$pid" -o pid,etime,cmd
    else
        echo "proxy pool is not running"
        return 1
    fi
}

check_pool() {
    if [[ ! -f "$CONFIG" ]]; then
        echo "missing proxy pool config: $CONFIG" >&2
        return 1
    fi
    local ports
    mapfile -t ports < <(jq -r '.inbounds[] | select(.type == "mixed") | .listen_port' "$CONFIG")
    if [[ "${#ports[@]}" -eq 0 ]]; then
        echo "proxy pool config has no mixed inbounds" >&2
        return 1
    fi
    local failed=0
    for port in "${ports[@]}"; do
        local ip
        if ip="$(curl -sS --max-time 10 -x "http://127.0.0.1:$port" https://api.ipify.org 2>/dev/null)"; then
            echo "127.0.0.1:$port -> $ip"
        else
            echo "127.0.0.1:$port -> FAILED" >&2
            failed=1
        fi
    done
    return "$failed"
}

case "${1:-}" in
    start)   start_pool ;;
    stop)    stop_pool ;;
    restart) stop_pool; start_pool ;;
    status)  status_pool ;;
    check)   check_pool ;;
    *)       usage ;;
esac
