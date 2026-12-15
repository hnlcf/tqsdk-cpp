#!/usr/bin/env bash
# Establish a reverse SSH tunnel from a NATed remote agent host to the manager
# node host. This is the supported no-VPN workaround for NAT traversal; a native
# node-initiated reverse gateway transport is not implemented yet.
#
# Run on the NATed host (systemd Restart=always recommended):
#   ./scripts/reverse_ssh_tunnel.sh --node-host user@manager-host \
#       --agent-port 18443 --gateway-port 15330 --gateway-port 15331
#
# Or configure in config/reverse-tunnel.env:
#   TQSDK_REVERSE_SSH_TARGET=user@manager-host
#   TQSDK_REVERSE_AGENT_PORT=18443
#   TQSDK_REVERSE_GATEWAY_PORTS="15330 15331"
#   TQSDK_REVERSE_SSH_PORT=22
#   TQSDK_REVERSE_SSH_IDENTITY=/home/agent/.ssh/id_ed25519
#
# The manager host receives loopback listeners on each port (-R 127.0.0.1:PORT).
# Node/host config then uses:
#   host url       = https://127.0.0.1:18443  (server_name = agent internal DNS)
#   gateway ipc    = tcp advertise_host 127.0.0.1 port 15330, data_tls enabled
# Keep the remote agent/gateway mTLS verification enabled; SSH only carries TCP.
set -Eeuo pipefail

TARGET="${TQSDK_REVERSE_SSH_TARGET:-}"
AGENT_PORT="${TQSDK_REVERSE_AGENT_PORT:-18443}"
GATEWAY_PORTS="${TQSDK_REVERSE_GATEWAY_PORTS:-}"
SSH_PORT="${TQSDK_REVERSE_SSH_PORT:-22}"
IDENTITY="${TQSDK_REVERSE_SSH_IDENTITY:-}"
PRINT_ONLY=0

usage() {
    sed -n '2,24p' "$0" | sed 's/^# \{0,1\}//'
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --node-host) TARGET="${2:?--node-host requires user@host}"; shift 2 ;;
        --agent-port) AGENT_PORT="${2:?--agent-port requires a port}"; shift 2 ;;
        --gateway-port) GATEWAY_PORTS="${GATEWAY_PORTS:+$GATEWAY_PORTS }${2:?--gateway-port requires a port}"; shift 2 ;;
        --gateway-ports) GATEWAY_PORTS="${GATEWAY_PORTS:+$GATEWAY_PORTS }${2:?--gateway-ports requires ports}"; shift 2 ;;
        --ssh-port) SSH_PORT="${2:?--ssh-port requires a port}"; shift 2 ;;
        --identity) IDENTITY="${2:?--identity requires a file}"; shift 2 ;;
        --print-only) PRINT_ONLY=1; shift ;;
        -h|--help) usage; exit 0 ;;
        *) echo "unknown argument: $1" >&2; exit 2 ;;
    esac
done

if [[ -z "$TARGET" ]]; then
    echo "missing --node-host / TQSDK_REVERSE_SSH_TARGET" >&2
    exit 2
fi
for port in "$AGENT_PORT" "$SSH_PORT" ${GATEWAY_PORTS//,/ }; do
    [[ "$port" =~ ^[0-9]+$ ]] || { echo "invalid port: $port" >&2; exit 2; }
done

ssh_args=(
    -N -T
    -p "$SSH_PORT"
    -o ExitOnForwardFailure=yes
    -o ServerAliveInterval=30
    -o ServerAliveCountMax=3
    -o TCPKeepAlive=yes
)
if [[ -n "$IDENTITY" ]]; then
    ssh_args+=(-i "$IDENTITY")
fi
if [[ -n "${TQSDK_REVERSE_SSH_OPTIONS:-}" ]]; then
    # shellcheck disable=SC2206
    extra_options=(${TQSDK_REVERSE_SSH_OPTIONS})
    ssh_args+=("${extra_options[@]}")
fi

declare -A seen=()
add_forward() {
    local port="$1"
    [[ -n "${seen[$port]:-}" ]] && return 0
    seen[$port]=1
    ssh_args+=(-R "127.0.0.1:${port}:127.0.0.1:${port}")
}
add_forward "$AGENT_PORT"
for port in ${GATEWAY_PORTS//,/ }; do
    [[ -n "$port" ]] && add_forward "$port"
done

if [[ "$PRINT_ONLY" == "1" ]]; then
    printf 'ssh'
    printf ' %q' "${ssh_args[@]}" "$TARGET"
    printf '\n'
    exit 0
fi
exec ssh "${ssh_args[@]}" "$TARGET"
