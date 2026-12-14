#!/usr/bin/env bash
# Generate or rotate a small static PKI for TQSDK agent/gateway/archive mTLS.
#
# Usage:
#   ./scripts/gen_mtls_certs.sh --out-dir config/tls \
#       --dns agent-a.internal --dns gateway-a.internal --ip 10.0.0.12
#   ./scripts/gen_mtls_certs.sh --out-dir config/tls --reuse-ca --force
#
# Produces ca.pem/ca.key and leaf pairs agent.pem/agent.key,
# node.pem/node.key, gateway.pem/gateway.key, archive.pem/archive.key.
# Leaf certificate SANs always include localhost, 127.0.0.1 and ::1, plus every
# --dns/--ip argument. Private keys are 0600; directories are 0700.
set -Eeuo pipefail

OUT_DIR="${TQSDK_TLS_DIR:-config/tls}"
DAYS="${TQSDK_TLS_DAYS:-825}"
REUSE_CA=0
FORCE=0
DNS_NAMES=()
IP_ADDRS=()

usage() {
    sed -n '2,14p' "$0" | sed 's/^# \{0,1\}//'
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --out-dir) OUT_DIR="${2:?--out-dir requires a directory}"; shift 2 ;;
        --days) DAYS="${2:?--days requires a number}"; shift 2 ;;
        --reuse-ca) REUSE_CA=1; shift ;;
        --force) FORCE=1; shift ;;
        --dns) DNS_NAMES+=("${2:?--dns requires a name}"); shift 2 ;;
        --ip) IP_ADDRS+=("${2:?--ip requires an address}"); shift 2 ;;
        -h|--help) usage; exit 0 ;;
        *) echo "unknown argument: $1" >&2; exit 2 ;;
    esac
done

command -v openssl >/dev/null || { echo "openssl is required" >&2; exit 1; }
umask 077
mkdir -p "$OUT_DIR"
chmod 0700 "$OUT_DIR"
OUT_DIR="$(cd "$OUT_DIR" && pwd)"

if [[ "$FORCE" != "1" ]]; then
    for name in agent node gateway archive; do
        if [[ -e "$OUT_DIR/$name.pem" || -e "$OUT_DIR/$name.key" ]]; then
            echo "refusing to overwrite existing leaf certs in $OUT_DIR (use --force)" >&2
            exit 2
        fi
    done
fi

if [[ "$REUSE_CA" != "1" || ! -f "$OUT_DIR/ca.pem" || ! -f "$OUT_DIR/ca.key" ]]; then
    openssl genrsa -out "$OUT_DIR/ca.key" 4096 >/dev/null 2>&1
    openssl req -x509 -new -nodes -key "$OUT_DIR/ca.key" -sha256 -days "$DAYS" \
        -subj "/CN=TQSDK Local CA" -out "$OUT_DIR/ca.pem" >/dev/null 2>&1
    chmod 0600 "$OUT_DIR/ca.key"
    echo "generated CA: $OUT_DIR/ca.pem"
fi

san_entries=("DNS:localhost" "IP:127.0.0.1" "IP:::1")
for name in "${DNS_NAMES[@]}"; do
    [[ -n "$name" ]] && san_entries+=("DNS:$name")
done
for addr in "${IP_ADDRS[@]}"; do
    [[ -n "$addr" ]] && san_entries+=("IP:$addr")
done
SAN_LINE="$(IFS=,; echo "${san_entries[*]}")"
EXT_FILE="$OUT_DIR/openssl-leaf.ext"
cat >"$EXT_FILE" <<EOF
basicConstraints=CA:FALSE
keyUsage=digitalSignature,keyEncipherment
extendedKeyUsage=serverAuth,clientAuth
subjectAltName=$SAN_LINE
EOF
chmod 0600 "$EXT_FILE"

for name in agent node gateway archive; do
    openssl genrsa -out "$OUT_DIR/$name.key" 2048 >/dev/null 2>&1
    openssl req -new -key "$OUT_DIR/$name.key" \
        -subj "/CN=tqsdk-$name" -out "$OUT_DIR/$name.csr" >/dev/null 2>&1
    openssl x509 -req -in "$OUT_DIR/$name.csr" \
        -CA "$OUT_DIR/ca.pem" -CAkey "$OUT_DIR/ca.key" -CAcreateserial \
        -out "$OUT_DIR/$name.pem" -days "$DAYS" -sha256 \
        -extfile "$EXT_FILE" >/dev/null 2>&1
    chmod 0600 "$OUT_DIR/$name.key" "$OUT_DIR/$name.pem"
    rm -f "$OUT_DIR/$name.csr"
    echo "generated leaf: $OUT_DIR/$name.pem"
done
rm -f "$EXT_FILE" "$OUT_DIR/ca.srl"
chmod 0600 "$OUT_DIR"/*.pem "$OUT_DIR"/*.key
echo "note: rotate leaf certs by updating files and restarting the affected"
echo "      tqsdk-agent / tqsdk-node / tqsdk-archived services."
