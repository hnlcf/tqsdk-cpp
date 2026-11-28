#!/usr/bin/env bash
# Build an RPM from an already-prepared staging tree.
set -euo pipefail

ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
STAGE=${1:?staging directory required}
OUTPUT=${2:?output directory required}
VERSION=${3:?version required}
ARCH=${4:-x86_64}
SPEC_TEMPLATE=${5:-tqsdk.spec.in}
# RPM forbids '-' in Version, so pre-release tags pass the numeric base here and
# the marker as the release (e.g. 0.4.2 + 0.rc1 -> 0.4.2-0.rc1).
RELEASE=${6:-1}
RPMBUILD=${TQSDK_RPMBUILD:-$(command -v rpmbuild || true)}

if [[ -z "$RPMBUILD" ]]; then
    echo "rpmbuild not found; install rpm-build and set TQSDK_RPMBUILD if needed" >&2
    exit 2
fi

TMP=$(mktemp -d)
trap 'rm -rf "$TMP"' EXIT
mkdir -p "$TMP/SPECS" "$TMP/SOURCES" "$TMP/BUILD" "$TMP/BUILDROOT" "$TMP/RPMS" "$TMP/SRPMS"
CTP_LIBS=""
if compgen -G "$STAGE/opt/tqsdk-cpp/lib/libthost*.so*" >/dev/null; then
    CTP_LIBS="/opt/tqsdk-cpp/lib/libthost*.so*"
fi
CTP_HEADERS=""
if compgen -G "$STAGE/opt/tqsdk-cpp/include/*.h" >/dev/null; then
    CTP_HEADERS="/opt/tqsdk-cpp/include/*.h"
fi
sed -e "s#@STAGE@#$STAGE#g" \
    -e "s#@VERSION@#$VERSION#g" \
    -e "s#@RELEASE@#$RELEASE#g" \
    -e "s#@ARCH@#$ARCH#g" \
    -e "s#@CTP_LIBS@#$CTP_LIBS#g" \
    -e "s#@CTP_HEADERS@#$CTP_HEADERS#g" \
    "$ROOT/deploy/package/$SPEC_TEMPLATE" >"$TMP/SPECS/${SPEC_TEMPLATE%.in}.spec"

mkdir -p "$OUTPUT"
if ! "$RPMBUILD" -bb "$TMP/SPECS/${SPEC_TEMPLATE%.in}.spec" \
    --define "_topdir $TMP" \
    --define "_arch $ARCH" \
    >/tmp/tqsdk_rpmbuild.log 2>&1; then
    echo "rpmbuild failed; log follows:" >&2
    cat /tmp/tqsdk_rpmbuild.log >&2
    exit 1
fi
cp "$TMP/RPMS/$ARCH"/*.rpm "$OUTPUT"/
echo "$OUTPUT/$(basename "$(find "$TMP/RPMS/$ARCH" -name '*.rpm' -print -quit)")"
