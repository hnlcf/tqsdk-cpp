#!/usr/bin/env bash
# Renew local leaf certificates signed by the local CA when they are close to
# expiry. Intended for a weekly off-hours systemd timer (or manual operation).
#
# Usage:
#   ./scripts/rotate_mtls_certs.sh --out-dir config/tls --renew-days 30 [--reload]
#       [--dns name ...] [--ip addr ...] [--name agent ...]
#
# Existing leaf SANs are preserved when possible; --dns/--ip are appended (and
# are used when a leaf has no existing certificate). Old leaves are archived in
# <out-dir>/.rotated-<stamp>/ before replacement. --reload restarts active
# tqsdk-agent/tqsdk-node/tqsdk-archived user units after a rotation.
set -Eeuo pipefail

OUT_DIR="${TQSDK_TLS_DIR:-config/tls}"
RENEW_DAYS="${TQSDK_TLS_RENEW_DAYS:-30}"
RELOAD=0
DNS_NAMES=()
IP_ADDRS=()
LEAF_NAMES=()

while [[ $# -gt 0 ]]; do
    case "$1" in
        --out-dir) OUT_DIR="${2:?--out-dir requires a directory}"; shift 2 ;;
        --renew-days) RENEW_DAYS="${2:?--renew-days requires a number}"; shift 2 ;;
        --reload) RELOAD=1; shift ;;
        --dns) DNS_NAMES+=("${2:?--dns requires a name}"); shift 2 ;;
        --ip) IP_ADDRS+=("${2:?--ip requires an address}"); shift 2 ;;
        --name) LEAF_NAMES+=("${2:?--name requires a value}"); shift 2 ;;
        -h|--help)
            sed -n '2,12p' "$0" | sed 's/^# \{0,1\}//'
            exit 0
            ;;
        *) echo "unknown argument: $1" >&2; exit 2 ;;
    esac
done

command -v openssl >/dev/null || { echo "openssl is required" >&2; exit 1; }
if [[ ! -d "$OUT_DIR" || ! -f "$OUT_DIR/ca.pem" || ! -f "$OUT_DIR/ca.key" ]]; then
    echo "no local CA pair in $OUT_DIR; skipping certificate rotation"
    exit 0
fi
OUT_DIR="$(cd "$OUT_DIR" && pwd)"
if (( ${#LEAF_NAMES[@]} == 0 )); then
    LEAF_NAMES=(agent node gateway archive)
fi

umask 077
STAMP="$(date -u +%Y%m%dT%H%M%SZ)"
ARCHIVE_DIR="$OUT_DIR/.rotated-$STAMP"
ROTATED=0

extract_sans() {
    local cert="$1"
    openssl x509 -in "$cert" -noout -ext subjectAltName 2>/dev/null \
        | tail -n +2 \
        | tr -d '\n ' \
        | sed -e 's/IPAddress:/IP:/g' -e 's/IP:0:0:0:0:0:0:0:1/IP:::1/g'
}

for name in "${LEAF_NAMES[@]}"; do
    cert="$OUT_DIR/$name.pem"
    key="$OUT_DIR/$name.key"
    needs_rotation=0
    if [[ ! -f "$cert" || ! -f "$key" ]]; then
        needs_rotation=1
    elif ! openssl x509 -in "$cert" -noout -checkend $((RENEW_DAYS * 86400)) >/dev/null 2>&1; then
        needs_rotation=1
    fi
    if [[ "$needs_rotation" == "0" ]]; then
        echo "ok: $name.pem is valid beyond ${RENEW_DAYS} days"
        continue
    fi

    san_entries=("DNS:localhost" "IP:127.0.0.1" "IP:::1")
    existing_sans=""
    if [[ -f "$cert" ]]; then
        existing_sans="$(extract_sans "$cert" || true)"
    fi
    if [[ -n "$existing_sans" ]]; then
        IFS=',' read -r -a existing_entries <<<"$existing_sans"
        for entry in "${existing_entries[@]}"; do
            [[ -n "$entry" ]] && san_entries+=("$entry")
        done
    fi
    for value in "${DNS_NAMES[@]}"; do
        [[ -n "$value" ]] && san_entries+=("DNS:$value")
    done
    for addr in "${IP_ADDRS[@]}"; do
        [[ -n "$addr" ]] && san_entries+=("IP:$addr")
    done
    # Deduplicate while preserving order.
    declare -A seen=()
    unique_entries=()
    for entry in "${san_entries[@]}"; do
        if [[ -z "${seen[$entry]:-}" ]]; then
            seen[$entry]=1
            unique_entries+=("$entry")
        fi
    done
    SAN_LINE="$(IFS=,; echo "${unique_entries[*]}")"
    EXT_FILE="$OUT_DIR/openssl-rotate.ext"
    cat >"$EXT_FILE" <<EOF
basicConstraints=CA:FALSE
keyUsage=digitalSignature,keyEncipherment
extendedKeyUsage=serverAuth,clientAuth
subjectAltName=$SAN_LINE
EOF
    chmod 0600 "$EXT_FILE"
    NEW_KEY="$OUT_DIR/.$name.key.new"
    NEW_CSR="$OUT_DIR/.$name.csr.new"
    NEW_CERT="$OUT_DIR/.$name.pem.new"
    rm -f "$NEW_KEY" "$NEW_CSR" "$NEW_CERT"
    openssl genrsa -out "$NEW_KEY" 2048 >/dev/null 2>&1
    openssl req -new -key "$NEW_KEY" -subj "/CN=tqsdk-$name" \
        -out "$NEW_CSR" >/dev/null 2>&1
    openssl x509 -req -in "$NEW_CSR" \
        -CA "$OUT_DIR/ca.pem" -CAkey "$OUT_DIR/ca.key" -CAcreateserial \
        -out "$NEW_CERT" -days "${TQSDK_TLS_DAYS:-825}" -sha256 \
        -extfile "$EXT_FILE" >/dev/null 2>&1
    chmod 0600 "$NEW_KEY" "$NEW_CERT"
    mkdir -p "$ARCHIVE_DIR"
    chmod 0700 "$ARCHIVE_DIR"
    if [[ -f "$cert" ]]; then
        mv "$cert" "$ARCHIVE_DIR/$name.pem"
    fi
    if [[ -f "$key" ]]; then
        mv "$key" "$ARCHIVE_DIR/$name.key"
    fi
    mv "$NEW_KEY" "$key"
    mv "$NEW_CERT" "$cert"
    rm -f "$NEW_CSR" "$EXT_FILE" "$OUT_DIR/ca.srl"
    ROTATED=$((ROTATED + 1))
    echo "rotated: $name.pem (old copy in $ARCHIVE_DIR)"
done

if [[ "$ROTATED" == "0" ]]; then
    echo "certificate rotation complete: no leaves needed renewal"
    exit 0
fi
echo "certificate rotation complete: rotated $ROTATED leaf certificate(s)"
if [[ "$RELOAD" == "1" ]]; then
    for unit in tqsdk-archived.service tqsdk-node.service tqsdk-agent.service; do
        if systemctl --user is-active --quiet "$unit" 2>/dev/null; then
            systemctl --user restart "$unit" || true
            echo "reloaded: $unit"
        fi
    done
fi
