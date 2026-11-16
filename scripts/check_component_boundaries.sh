#!/usr/bin/env bash
# Verify that the two process binaries do not pull the wrong component library.
set -euo pipefail
BUILD=${1:-build-ui}
GW="$BUILD/tqsdk-gw"
NODE="$BUILD/tqsdk-node"
[[ -x "$GW" && -x "$NODE" ]] || { echo "missing $GW or $NODE" >&2; exit 2; }

gw_deps=$(ldd "$GW")
node_deps=$(ldd "$NODE")
if grep -Eq 'libtqsdk_node\.so|libtqsdk_node_config\.so' <<<"$gw_deps"; then
    echo "component boundary violation: tqsdk-gw links node component" >&2
    echo "$gw_deps" >&2
    exit 1
fi
if grep -Eq 'libtqsdk_gateway\.so|libtqsdk_gateway_config\.so|libtqsdk_ctp\.so' <<<"$node_deps"; then
    echo "component boundary violation: tqsdk-node links gateway/CTP component" >&2
    echo "$node_deps" >&2
    exit 1
fi
echo "component boundaries: PASS"
