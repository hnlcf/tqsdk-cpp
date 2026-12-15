#!/usr/bin/env bash
# Generate or issue a small static PKI for TQSDK agent/gateway/archive mTLS.
#
# Usage:
#   ./scripts/gen_mtls_certs.sh --out-dir config/tls \
#       --dns agent-a.internal --dns gateway-a.internal --ip 10.0.0.12
#   ./scripts/gen_mtls_certs.sh --out-dir config/tls --reuse-ca --force
#   ./scripts/gen_mtls_certs.sh --out-dir config/tls --csr-only --name remote-agent \
#       --dns agent-remote.internal
#   ./scripts/gen_mtls_certs.sh --out-dir config/tls --sign-csr remote-agent.csr \
#       --name remote-agent
#
# Default mode produces ca.pem/ca.key and leaf pairs agent.pem/agent.key,
# node.pem/node.key, gateway.pem/gateway.key, archive.pem/archive.key.
# --name limits default mode to one leaf; --csr-only writes NAME.key/NAME.csr
# for remote enrollment; --sign-csr signs a CSR with the local CA.
# Leaf SANs always include localhost, 127.0.0.1 and ::1, plus --dns/--ip.
# Private keys/certs are 0600; directories are 0700.
set -Eeuo pipefail

OUT_DIR="${TQSDK_TLS_DIR:-config/tls}"
DAYS="${TQSDK_TLS_DAYS:-825}"
REUSE_CA=0
FORCE=0
CSR_ONLY=0
SIGN_CSR=""
NAME=""
DNS_NAMES=()
IP_ADDRS=()

usage() {
    sed -n '2,18p' "$0" | sed 's/^# \{0,1\}//'
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --out-dir) OUT_DIR="${2:?--out-dir requires a directory}"; shift 2 ;;
        --days) DAYS="${2:?--days requires a number}"; shift 2 ;;
        --reuse-ca) REUSE_CA=1; shift ;;
        --force) FORCE=1; shift ;;
        --name) NAME="${2:?--name requires a value}"; shift 2 ;;
        --csr-only) CSR_ONLY=1; shift ;;
        --sign-csr) SIGN_CSR="${2:?--sign-csr requires a CSR path}"; shift 2 ;;
        --dns) DNS_NAMES+=("${2:?--dns requires a name}"); shift 2 ;;
        --ip) IP_ADDRS+=("${2:?--ip requires an address}"); shift 2 ;;
        -h|--help) usage; exit 0 ;;
        *) echo "unknown argument: $1" >&2; exit 2 ;;
    esac
done

if [[ "$CSR_ONLY" == "1" && -n "$SIGN_CSR" ]]; then
    echo "--csr-only and --sign-csr are mutually exclusive" >&2
    exit 2
fi
if [[ -n "$NAME" && ! "$NAME" =~ ^[A-Za-z0-9._-]+$ ]]; then
    echo "--name may only contain letters, digits, '.', '_' and '-'" >&2
    exit 2
fi
if [[ "$CSR_ONLY" == "1" && -z "$NAME" ]]; then
    echo "--csr-only requires --name" >&2
    exit 2
fi
if [[ -n "$SIGN_CSR" && -z "$NAME" ]]; then
    echo "--sign-csr requires --name" >&2
    exit 2
fi

command -v openssl >/dev/null || { echo "openssl is required" >&2; exit 1; }
umask 077
mkdir -p "$OUT_DIR"
chmod 0700 "$OUT_DIR"
OUT_DIR="$(cd "$OUT_DIR" && pwd)"

san_entries=("DNS:localhost" "IP:127.0.0.1" "IP:::1")
for value in "${DNS_NAMES[@]}"; do
    [[ -n "$value" ]] && san_entries+=("DNS:$value")
done
for addr in "${IP_ADDRS[@]}"; do
    [[ -n "$addr" ]] && san_entries+=("IP:$addr")
done
SAN_LINE="$(IFS=,; echo "${san_entries[*]}")"

write_ext_file() {
    EXT_FILE="$OUT_DIR/openssl-leaf.ext"
    cat >"$EXT_FILE" <<EOF
basicConstraints=CA:FALSE
keyUsage=digitalSignature,keyEncipherment
extendedKeyUsage=serverAuth,clientAuth
subjectAltName=$SAN_LINE
EOF
    chmod 0600 "$EXT_FILE"
}

if [[ "$CSR_ONLY" == "1" ]]; then
    if [[ "$FORCE" != "1" && ( -e "$OUT_DIR/$NAME.key" || -e "$OUT_DIR/$NAME.csr" ) ]]; then
        echo "refusing to overwrite existing $NAME.key/$NAME.csr (use --force)" >&2
        exit 2
    fi
    openssl genrsa -out "$OUT_DIR/$NAME.key" 2048 >/dev/null 2>&1
    openssl req -new -key "$OUT_DIR/$NAME.key" -subj "/CN=tqsdk-$NAME" \
        -addext "subjectAltName=$SAN_LINE" -out "$OUT_DIR/$NAME.csr" >/dev/null 2>&1
    chmod 0600 "$OUT_DIR/$NAME.key" "$OUT_DIR/$NAME.csr"
    echo "generated CSR: $OUT_DIR/$NAME.csr (key: $OUT_DIR/$NAME.key)"
    echo "sign on the CA host: ./scripts/gen_mtls_certs.sh --out-dir <ca-dir> \\"
    echo "    --sign-csr $OUT_DIR/$NAME.csr --name $NAME"
    exit 0
fi

if [[ -n "$SIGN_CSR" ]]; then
    if [[ ! -f "$SIGN_CSR" ]]; then
        echo "CSR not found: $SIGN_CSR" >&2
        exit 2
    fi
    if [[ ! -f "$OUT_DIR/ca.pem" || ! -f "$OUT_DIR/ca.key" ]]; then
        echo "signing requires existing $OUT_DIR/ca.pem and ca.key" >&2
        exit 2
    fi
    if [[ "$FORCE" != "1" && -e "$OUT_DIR/$NAME.pem" ]]; then
        echo "refusing to overwrite existing $OUT_DIR/$NAME.pem (use --force)" >&2
        exit 2
    fi
    # Preserve SAN entries requested in the CSR as well as CLI/default SANs.
    csr_sans_raw="$(openssl req -in "$SIGN_CSR" -noout -text 2>/dev/null \
        | awk '/X509v3 Subject Alternative Name:/{getline; gsub(/^[ \t]+|[ \t]+$/, ""); gsub(/IP Address:/, "IP:"); gsub(/, /, ","); print}' || true)"
    if [[ -n "$csr_sans_raw" ]]; then
        base_sans="$SAN_LINE"
        IFS=',' read -r -a csr_entries <<<"$csr_sans_raw"
        for entry in "${csr_entries[@]}"; do
            [[ -z "$entry" ]] && continue
            case ",$base_sans," in
                *",$entry,"*) ;;
                *) base_sans="$base_sans,$entry" ;;
            esac
        done
        SAN_LINE="$base_sans"
    fi
    write_ext_file
    openssl x509 -req -in "$SIGN_CSR" \
        -CA "$OUT_DIR/ca.pem" -CAkey "$OUT_DIR/ca.key" -CAcreateserial \
        -out "$OUT_DIR/$NAME.pem" -days "$DAYS" -sha256 \
        -extfile "$EXT_FILE" >/dev/null 2>&1
    chmod 0600 "$OUT_DIR/$NAME.pem"
    rm -f "$EXT_FILE" "$OUT_DIR/ca.srl"
    echo "signed leaf: $OUT_DIR/$NAME.pem"
    exit 0
fi

if [[ -n "$NAME" ]]; then
    LEAF_NAMES=("$NAME")
else
    LEAF_NAMES=(agent node gateway archive)
fi

if [[ "$FORCE" != "1" ]]; then
    for name in "${LEAF_NAMES[@]}"; do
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

write_ext_file

for name in "${LEAF_NAMES[@]}"; do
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
