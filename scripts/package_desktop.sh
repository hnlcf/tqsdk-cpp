#!/usr/bin/env bash
# Build TQSDK Board desktop and package it under /opt/tqsdk-board.
#
# Layout:
#   /opt/tqsdk-board/bin/tqsdk-board
#   /opt/tqsdk-board/lib/tqsdk-board/resources/{config,bin,extensions}
#   /usr/bin/tqsdk-board -> /opt/tqsdk-board/bin/tqsdk-board
#   /usr/share/applications/tqsdk-board.desktop
#
# Optional AppImage layout (usr/AppDir):
#   tqsdk-board.desktop, tqsdk-board.png, AppRun
#   usr/bin/tqsdk-board
#   usr/lib/tqsdk-board/resources/{config,bin,extensions}
#
# The path /opt/tqsdk-board/lib/<productName> is required by Tauri's Linux
# resource_dir resolver; the same relative layout is used under AppDir/usr so
# the AppImage resolves resources without installation. The symlink makes
# desktop launchers work without copying the binary to /usr/bin.
#
# AppImage requires appimagetool. It is resolved from TQSDK_APPIMAGETOOL,
# $ROOT/appimagetool-<arch>.AppImage, $ROOT/tools/..., or PATH.
#
# Formats: deb,rpm,appimage (default deb,rpm). AppImage output is
# tqsdk-board-<version>-<arch>.AppImage.
set -Eeuo pipefail

ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
BUILD_DIR=${TQSDK_DESKTOP_BUILD_DIR:-$ROOT/build-package}
OUT=${TQSDK_DESKTOP_OUTPUT_DIR:-$ROOT/dist}
VERSION=${TQSDK_DESKTOP_VERSION:-}
FORMATS=${TQSDK_DESKTOP_FORMATS:-deb,rpm}
SKIP_BUILD=${TQSDK_SKIP_TAURI_BUILD:-0}
APP_DIR="$ROOT/board/apps/desktop"
RESOURCE_DIR="$APP_DIR/src-tauri/resources"
TAURI_TARGET="$APP_DIR/target/release"
RESOURCE_BIN="$RESOURCE_DIR/bin"

while [[ $# -gt 0 ]]; do
    case "$1" in
    --build-dir) BUILD_DIR=$2; shift 2 ;;
    --output-dir) OUT=$2; shift 2 ;;
    --version) VERSION=$2; shift 2 ;;
    --formats) FORMATS=$2; shift 2 ;;
    --skip-build) SKIP_BUILD=1; shift ;;
    -h|--help)
        sed -n '2,24p' "$0" | sed 's/^# \{0,1\}//'
        exit 0
        ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
    esac
done

for binary in tqsdk-gw tqsdk-node; do
    if [[ ! -x "$BUILD_DIR/$binary" ]]; then
        echo "missing sidecar: $BUILD_DIR/$binary (build tqsdk-gw/tqsdk-node first)" >&2
        exit 2
    fi
done

mkdir -p "$RESOURCE_BIN" "$OUT"
# Resources/bin is generated and ignored, but an older run may have left
# dereferenced copies of the .so symlink chain here. Remove only files this
# script owns; keep unrelated/custom sidecars and .gitkeep.
rm -f "$RESOURCE_BIN"/tqsdk-gw "$RESOURCE_BIN"/tqsdk-node \
    "$RESOURCE_BIN"/libtqsdk_*.so* "$RESOURCE_BIN"/libtqsdk_*.dylib \
    "$RESOURCE_BIN"/libthost*.so* "$RESOURCE_BIN"/libthost*.dylib
cp -f "$BUILD_DIR/tqsdk-gw" "$RESOURCE_BIN/tqsdk-gw"
cp -f "$BUILD_DIR/tqsdk-node" "$RESOURCE_BIN/tqsdk-node"
# Preserve the symlink chain (.so -> .so.0 -> .so.X.Y.Z) instead of copying
# the same ELF payload three times.
find "$BUILD_DIR" -maxdepth 1 \
    \( -name 'libtqsdk_*.so*' -o -name 'libtqsdk_*.dylib' \) \
    -exec cp -a {} "$RESOURCE_BIN/" \;
if [[ -d "$BUILD_DIR/ctp-libs" ]]; then
    find "$BUILD_DIR/ctp-libs" -maxdepth 1 \
        \( -name '*.so*' -o -name '*.dylib' \) \
        -exec cp -a {} "$RESOURCE_BIN/" \;
fi
echo "desktop resources: $RESOURCE_BIN"

if [[ "$SKIP_BUILD" != "1" ]]; then
    if ! command -v pnpm >/dev/null 2>&1; then
        echo "pnpm is required for the Tauri build" >&2
        exit 3
    fi
    (cd "$ROOT/board" && pnpm install --frozen-lockfile)
    (cd "$ROOT/board" && pnpm --filter tqsdk-board-desktop exec tauri build --no-bundle)
fi

BINARY="$TAURI_TARGET/tqsdk-board"
[[ -x "$BINARY" ]] || {
    echo "missing desktop binary: $BINARY" >&2
    exit 2
}

if [[ -z "$VERSION" ]]; then
    VERSION=$(sed -n 's/^version = "\(.*\)"/\1/p' "$APP_DIR/src-tauri/Cargo.toml" | head -1)
fi
[[ -n "$VERSION" ]] || { echo "cannot determine desktop version" >&2; exit 2; }

# Pre-release tags (v0.4.2-rc1) cannot keep the '-' in deb/rpm versions:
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
# Release assets replace '~' with '.', which would make SHA256SUMS unusable;
# only the deb file name avoids it, the control Version keeps the '~'.
DEB_FILE_VERSION=${DEB_VERSION//\~/.}

ARCH=$(uname -m)
case "$ARCH" in
    x86_64|amd64) DEB_ARCH=amd64; RPM_ARCH=x86_64; APPIMAGE_ARCH=x86_64 ;;
    aarch64|arm64) DEB_ARCH=arm64; RPM_ARCH=aarch64; APPIMAGE_ARCH=aarch64 ;;
    *) DEB_ARCH=$ARCH; RPM_ARCH=$ARCH; APPIMAGE_ARCH=$ARCH ;;
esac
OUT=$(cd "$OUT" && pwd)
STAGE="$OUT/stage/tqsdk-board-desktop-$VERSION"
rm -rf "$STAGE"
mkdir -p \
    "$STAGE/opt/tqsdk-board/bin" \
    "$STAGE/opt/tqsdk-board/lib/tqsdk-board" \
    "$STAGE/usr/bin" \
    "$STAGE/usr/share/applications" \
    "$STAGE/usr/share/icons/hicolor/128x128/apps"

install -m 0755 "$BINARY" "$STAGE/opt/tqsdk-board/bin/tqsdk-board"
cp -a "$RESOURCE_DIR/." "$STAGE/opt/tqsdk-board/lib/tqsdk-board/resources/"
ln -s /opt/tqsdk-board/bin/tqsdk-board "$STAGE/usr/bin/tqsdk-board"
install -m 0644 "$APP_DIR/src-tauri/icons/128x128.png" \
    "$STAGE/usr/share/icons/hicolor/128x128/apps/tqsdk-board.png"

cat >"$STAGE/usr/share/applications/tqsdk-board.desktop" <<'DESKTOP'
[Desktop Entry]
Type=Application
Name=TQSDK Board
Comment=Futures and options workstation
Exec=/opt/tqsdk-board/bin/tqsdk-board
Icon=tqsdk-board
Terminal=false
Categories=Office;Finance;
StartupNotify=true
DESKTOP

echo "desktop staging: $STAGE"

resolve_appimagetool() {
    local explicit=${TQSDK_APPIMAGETOOL:-}
    if [[ -n "$explicit" ]]; then
        if [[ -x "$explicit" ]]; then
            printf '%s\n' "$explicit"
            return 0
        fi
        echo "TQSDK_APPIMAGETOOL is not executable: $explicit" >&2
        return 1
    fi

    local candidates=(
        "$ROOT/appimagetool-${APPIMAGE_ARCH}.AppImage"
        "$ROOT/tools/appimagetool-${APPIMAGE_ARCH}.AppImage"
    )
    if command -v appimagetool >/dev/null 2>&1; then
        candidates+=("$(command -v appimagetool)")
    fi
    local candidate
    for candidate in "${candidates[@]}"; do
        if [[ -x "$candidate" ]]; then
            printf '%s\n' "$candidate"
            return 0
        fi
    done
    return 1
}

build_appimage() {
    local appdir tool tool_args=()
    appdir="$OUT/stage/tqsdk-board-appimage-$VERSION"
    tool=$(resolve_appimagetool) || {
        echo "appimagetool not found: set TQSDK_APPIMAGETOOL or place appimagetool-${APPIMAGE_ARCH}.AppImage in $ROOT" >&2
        return 2
    }

    rm -rf "$appdir"
    mkdir -p \
        "$appdir/usr/bin" \
        "$appdir/usr/lib/tqsdk-board" \
        "$appdir/usr/share/icons/hicolor/128x128/apps"
    install -m 0755 "$BINARY" "$appdir/usr/bin/tqsdk-board"
    cp -a "$RESOURCE_DIR/." "$appdir/usr/lib/tqsdk-board/resources/"
    install -m 0644 "$APP_DIR/src-tauri/icons/128x128.png" \
        "$appdir/tqsdk-board.png"
    install -m 0644 "$APP_DIR/src-tauri/icons/128x128.png" \
        "$appdir/usr/share/icons/hicolor/128x128/apps/tqsdk-board.png"

    cat >"$appdir/AppRun" <<'APPRUN'
#!/bin/sh
set -eu
HERE=$(dirname "$(readlink -f "$0")")
export APPDIR="$HERE"
exec "$HERE/usr/bin/tqsdk-board" "$@"
APPRUN
    chmod 0755 "$appdir/AppRun"

    cat >"$appdir/tqsdk-board.desktop" <<'APPDESKTOP'
[Desktop Entry]
Type=Application
Name=TQSDK Board
Comment=Futures and options workstation
Exec=tqsdk-board
Icon=tqsdk-board
Terminal=false
Categories=Office;Finance;
StartupNotify=true
X-AppImage-Name=TQSDK Board
APPDESKTOP

    # Tauri resolves ../lib/tqsdk-board relative to usr/bin, so the AppDir
    # mirrors the installed /opt/tqsdk-board layout under usr/.
    if [[ "$tool" == *.AppImage ]]; then
        tool_args+=(--appimage-extract-and-run)
    fi
    (
        cd "$OUT"
        ARCH="$APPIMAGE_ARCH" VERSION="$VERSION" \
            "$tool" "${tool_args[@]}" --no-appstream \
            --comp "${TQSDK_APPIMAGE_COMP:-gzip}" \
            "$appdir" "$OUT/tqsdk-board-${VERSION}-${APPIMAGE_ARCH}.AppImage"
    )
    echo "built $OUT/tqsdk-board-${VERSION}-${APPIMAGE_ARCH}.AppImage"
}

IFS=',' read -r -a REQUESTED <<<"$FORMATS"
for format in "${REQUESTED[@]}"; do
    case "$format" in
    deb)
        python3 "$ROOT/scripts/package_deb.py" \
            --stage "$STAGE" \
            --output "$OUT/tqsdk-board_${DEB_FILE_VERSION}_${DEB_ARCH}.deb" \
            --name tqsdk-board \
            --version "$DEB_VERSION" \
            --architecture "$DEB_ARCH" \
            --depends "libwebkit2gtk-4.1-0, libgtk-3-0, libc6, libstdc++6, libgcc-s1" \
            --description "TQSDK Board desktop workstation" \
            --description-body " Tauri desktop shell installed under /opt/tqsdk-board with local or remote tqsdk-node support." \
            --allow-no-node
        ;;
    rpm)
        if command -v rpmbuild >/dev/null 2>&1; then
            "$ROOT/scripts/package_rpm.sh" "$STAGE" "$OUT" "$VERSION_BASE" "$RPM_ARCH" tqsdk-board.spec.in "$RPM_RELEASE"
        else
            echo "skip rpm: rpmbuild not found" >&2
        fi
        ;;
    appimage)
        build_appimage
        ;;
    *)
        echo "unsupported desktop package format: $format" >&2
        exit 2
        ;;
    esac
done

SUM_FILE="$OUT/tqsdk-board-desktop-$VERSION.SHA256SUMS"
: >"$SUM_FILE"
for file in \
    "$OUT/tqsdk-board_${DEB_FILE_VERSION}"*.deb \
    "$OUT/tqsdk-board-${VERSION_BASE}"-*.rpm \
    "$OUT/tqsdk-board-${VERSION}"*.AppImage; do
    [[ -f "$file" ]] || continue
    (cd "$OUT" && sha256sum "$(basename "$file")") >>"$SUM_FILE"
done
echo "desktop packages: $OUT"
