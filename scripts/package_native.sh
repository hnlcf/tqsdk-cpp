#!/usr/bin/env bash
# Package a native AOT client bundle into tar/deb/rpm artifacts.
#
# Usage:
#   ./scripts/package_native.sh --aot-dir /path/to/aot --version 0.5.0 \
#       --formats tar,deb,rpm [--output-dir dist-native]
#
# The AOT directory must contain TqSdk.Desktop plus host/ and host/compiler/.
# deb packaging needs dpkg-deb; rpm packaging needs rpmbuild. Missing tools
# skip only that requested format with an explicit error.
set -Eeuo pipefail

ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
AOT_DIR=${TQSDK_NATIVE_AOT_DIR:-}
VERSION=${TQSDK_NATIVE_VERSION:-}
FORMATS=${TQSDK_NATIVE_FORMATS:-tar}
OUT=${TQSDK_NATIVE_OUTPUT_DIR:-$ROOT/dist-native}

while [[ $# -gt 0 ]]; do
    case "$1" in
    --aot-dir) AOT_DIR=$2; shift 2 ;;
    --version) VERSION=$2; shift 2 ;;
    --formats) FORMATS=$2; shift 2 ;;
    --output-dir) OUT=$2; shift 2 ;;
    -h|--help)
        sed -n '2,15p' "$0" | sed 's/^# \{0,1\}//'
        exit 0
        ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
    esac
done

[[ -n "$AOT_DIR" ]] || { echo "--aot-dir is required" >&2; exit 2; }
[[ -n "$VERSION" ]] || { echo "--version is required" >&2; exit 2; }
[[ -x "$AOT_DIR/TqSdk.Desktop" ]] || {
    echo "missing AOT client: $AOT_DIR/TqSdk.Desktop" >&2
    exit 2
}

# A pre-release tag such as v0.4.2-rc1 becomes 0.4.2-rc1 here. Debian and RPM
# both reject '-' inside the upstream version, so use their native spelling:
#   deb: 0.4.2~rc1  (sorts before 0.4.2)
#   rpm: Version 0.4.2, Release 0.rc1
VERSION_BASE=$VERSION
VERSION_PRE=""
if [[ "$VERSION" == *-* ]]; then
    VERSION_BASE=${VERSION%%-*}
    VERSION_PRE=${VERSION#*-}
fi
DEB_VERSION=$VERSION_BASE
RPM_RELEASE=1
if [[ -n "$VERSION_PRE" ]]; then
    DEB_VERSION="$VERSION_BASE~$VERSION_PRE"
    RPM_RELEASE="0.${VERSION_PRE//-/.}"
fi
# GitHub release assets turn '~' into '.', so keep the file name free of '~'
# while the deb control Version keeps it for correct dpkg ordering.
DEB_FILE_VERSION=${DEB_VERSION//\~/.}

ARCH=$(uname -m)
case "$ARCH" in
    x86_64|amd64) DEB_ARCH=amd64; RPM_ARCH=x86_64; ARCH_LABEL=x86_64 ;;
    aarch64|arm64) DEB_ARCH=arm64; RPM_ARCH=aarch64; ARCH_LABEL=aarch64 ;;
    *) DEB_ARCH=$ARCH; RPM_ARCH=$ARCH; ARCH_LABEL=$ARCH ;;
esac

mkdir -p "$OUT"
OUT=$(cd "$OUT" && pwd)
ROOT_STAGE="$OUT/stage/tqsdk-native-$VERSION"
rm -rf "$ROOT_STAGE"
mkdir -p "$ROOT_STAGE/opt/tqsdk-native" \
    "$ROOT_STAGE/usr/share/applications"

cp -a "$AOT_DIR/." "$ROOT_STAGE/opt/tqsdk-native/"
find "$ROOT_STAGE/opt/tqsdk-native" \( -name '*.pdb' -o -name '*.dbg' \) -delete
chmod 0755 "$ROOT_STAGE/opt/tqsdk-native/TqSdk.Desktop"

cat >"$ROOT_STAGE/usr/share/applications/tqsdk-native.desktop" <<'DESKTOP'
[Desktop Entry]
Type=Application
Name=TQSDK Native
Comment=Futures and options workstation (Avalonia NativeAOT)
Exec=/opt/tqsdk-native/TqSdk.Desktop
Terminal=false
Categories=Office;Finance;
StartupNotify=true
DESKTOP

for format in ${FORMATS//,/ }; do
    case "$format" in
    tar|tgz)
        tar -C "$ROOT_STAGE" -czf \
            "$OUT/tqsdk-native-$VERSION-linux-$ARCH_LABEL.tar.gz" .
        echo "wrote $OUT/tqsdk-native-$VERSION-linux-$ARCH_LABEL.tar.gz"
        ;;
    deb)
        command -v dpkg-deb >/dev/null 2>&1 || {
            echo "dpkg-deb not found; cannot build deb" >&2
            exit 3
        }
        DEB_STAGE="$OUT/stage/deb-$VERSION"
        rm -rf "$DEB_STAGE"
        cp -a "$ROOT_STAGE" "$DEB_STAGE"
        mkdir -p "$DEB_STAGE/DEBIAN"
        cat >"$DEB_STAGE/DEBIAN/control" <<DEB
Package: tqsdk-native
Version: $DEB_VERSION
Section: utils
Priority: optional
Architecture: $DEB_ARCH
Maintainer: TQSDK
Description: TQSDK native Avalonia futures workstation
 A self-contained NativeAOT desktop client with isolated indicator and
 strategy host processes.
DEB
        dpkg-deb --build --root-owner-group "$DEB_STAGE" \
            "$OUT/tqsdk-native_${DEB_FILE_VERSION}_${DEB_ARCH}.deb"
        echo "wrote $OUT/tqsdk-native_${DEB_FILE_VERSION}_${DEB_ARCH}.deb"
        ;;
    rpm)
        command -v rpmbuild >/dev/null 2>&1 || {
            echo "rpmbuild not found; cannot build rpm" >&2
            exit 3
        }
        RPM_TOP="$OUT/stage/rpm-$VERSION"
        rm -rf "$RPM_TOP"
        mkdir -p "$RPM_TOP"/{BUILD,BUILDROOT,RPMS,SOURCES,SPECS,SRPMS}
        tar -C "$ROOT_STAGE" -czf \
            "$RPM_TOP/SOURCES/tqsdk-native-$VERSION.tar.gz" .
        cat >"$RPM_TOP/SPECS/tqsdk-native.spec" <<RPM
%global debug_package %{nil}
Name:           tqsdk-native
Version:        $VERSION_BASE
Release:        $RPM_RELEASE
Summary:        TQSDK native Avalonia futures workstation
License:        Proprietary
BuildArch:      $RPM_ARCH
Source0:        tqsdk-native-$VERSION.tar.gz
%description
Self-contained NativeAOT desktop client with isolated indicator and
strategy host processes.
%prep
%setup -q -c
%install
rm -rf %{buildroot}
mkdir -p %{buildroot}
cp -a . %{buildroot}/
%files
/opt/tqsdk-native
/usr/share/applications/tqsdk-native.desktop
RPM
        rpmbuild --define "_topdir $RPM_TOP" -bb \
            "$RPM_TOP/SPECS/tqsdk-native.spec" >/dev/null
        find "$RPM_TOP/RPMS" -name '*.rpm' -exec cp {} "$OUT/" \;
        echo "wrote rpm under $OUT"
        ;;
    *)
        echo "unknown format: $format" >&2
        exit 2
        ;;
    esac
done

echo "native package staging: $ROOT_STAGE"
