#!/usr/bin/env bash
# Copy the built C++ sidecars and their shared libraries into the Tauri
# resources directory, then optionally build the desktop bundle.
set -Eeuo pipefail

ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
BUILD_DIR=${TQSDK_DESKTOP_BUILD_DIR:-$ROOT/build-041}
RESOURCE_BIN="$ROOT/apps/desktop/src-tauri/resources/bin"
SKIP_TAURI=${TQSDK_SKIP_TAURI_BUILD:-0}

for binary in tqsdk-gw tqsdk-node; do
    if [[ ! -x "$BUILD_DIR/$binary" ]]; then
        echo "missing sidecar: $BUILD_DIR/$binary (build tqsdk-gw/tqsdk-node first)" >&2
        exit 2
    fi
done

mkdir -p "$RESOURCE_BIN"
cp -f "$BUILD_DIR/tqsdk-gw" "$RESOURCE_BIN/tqsdk-gw"
cp -f "$BUILD_DIR/tqsdk-node" "$RESOURCE_BIN/tqsdk-node"
# Linux/macOS runtimes resolve shared objects from this directory via the
# supervisor-provided LD_LIBRARY_PATH/DYLD_LIBRARY_PATH.
find "$BUILD_DIR" -maxdepth 1 -type f \
    \( -name 'libtqsdk_*.so*' -o -name 'libtqsdk_*.dylib' \) \
    -exec cp -f {} "$RESOURCE_BIN/" \;
if [[ -d "$BUILD_DIR/ctp-libs" ]]; then
    find "$BUILD_DIR/ctp-libs" -maxdepth 1 -type f \
        \( -name '*.so' -o -name '*.dylib' \) \
        -exec cp -f {} "$RESOURCE_BIN/" \;
fi

echo "desktop resources: $RESOURCE_BIN"
if [[ "$SKIP_TAURI" != "1" ]]; then
    if ! command -v pnpm >/dev/null 2>&1; then
        echo "pnpm is required for Tauri CLI" >&2
        exit 3
    fi
    (cd "$ROOT/apps/desktop" && pnpm install --silent && pnpm build)
fi
