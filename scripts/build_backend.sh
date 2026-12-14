#!/usr/bin/env bash
# One-shot backend build: CTP bridge + Rust workspace.
#
# Usage:
#   ./scripts/build_backend.sh                 # release build, no tests
#   ./scripts/build_backend.sh --test          # build + CTest + cargo test
#   ./scripts/build_backend.sh --debug --clean
#   ./scripts/build_backend.sh --offline
#
# Output:
#   dist/backend/bin/{tqsdk-gw,tqsdk-agent,tqsdk-node,tqsdk-archived,tqsdk-archive-cli}
#   dist/backend/lib/libtqsdk_ctp_bridge.so* + CTP runtime libs
#   dist/backend/include/tqsdk/ctp_bridge.h
set -Eeuo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD_DIR="${TQSDK_CTP_BUILD_DIR:-$ROOT/build-backend}"
OUT_DIR="${TQSDK_BACKEND_OUT_DIR:-$ROOT/dist/backend}"
PROFILE="release"
RUN_TESTS=0
CLEAN=0
OFFLINE=0
JOBS="${JOBS:-$(nproc 2>/dev/null || echo 2)}"

while [[ $# -gt 0 ]]; do
    case "$1" in
        --release) PROFILE="release"; shift ;;
        --debug) PROFILE="debug"; shift ;;
        --test) RUN_TESTS=1; shift ;;
        --clean) CLEAN=1; shift ;;
        --offline) OFFLINE=1; shift ;;
        --jobs) JOBS="${2:?--jobs requires a number}"; shift 2 ;;
        -h|--help)
            sed -n '2,18p' "$0" | sed 's/^# \{0,1\}//'
            exit 0
            ;;
        *) echo "unknown argument: $1" >&2; exit 2 ;;
    esac
done

if [[ "$CLEAN" == "1" ]]; then
    rm -rf "$BUILD_DIR" "$OUT_DIR"
fi

CARGO_ARGS=(build --workspace)
if [[ "$PROFILE" == "release" ]]; then
    CARGO_ARGS+=(--release)
fi
if [[ "$OFFLINE" == "1" ]]; then
    CARGO_ARGS+=(--offline)
fi

CMAKE_ARGS=(
    -S "$ROOT"
    -B "$BUILD_DIR"
    -G Ninja
    -DCMAKE_BUILD_TYPE=RelWithDebInfo
    -DTQSDK_BUILD_TESTS=ON
    -DCMAKE_EXPORT_COMPILE_COMMANDS=ON
)

# Prefer an explicit toolchain, then common local vcpkg locations.
VCPKG_TOOLCHAIN="${VCPKG_TOOLCHAIN_FILE:-}"
if [[ -z "$VCPKG_TOOLCHAIN" ]]; then
    for candidate in \
        "${VCPKG_ROOT:-}/scripts/buildsystems/vcpkg.cmake" \
        "$ROOT/vcpkg/scripts/buildsystems/vcpkg.cmake" \
        "/home/hnlcf/dev/vcpkg/scripts/buildsystems/vcpkg.cmake" \
        "$HOME/vcpkg/scripts/buildsystems/vcpkg.cmake"; do
        if [[ -f "$candidate" ]]; then
            VCPKG_TOOLCHAIN="$candidate"
            break
        fi
    done
fi
if [[ -n "$VCPKG_TOOLCHAIN" ]]; then
    manifest_mode=ON
    if [[ -f "$BUILD_DIR/CMakeCache.txt" ]] && grep -q '^VCPKG_MANIFEST_MODE:BOOL=OFF' "$BUILD_DIR/CMakeCache.txt"; then
        manifest_mode=OFF
    fi
    CMAKE_ARGS+=(
        -DCMAKE_TOOLCHAIN_FILE="$VCPKG_TOOLCHAIN"
        -DVCPKG_INSTALLED_DIR="${VCPKG_INSTALLED_DIR:-$ROOT/vcpkg_installed}"
        -DVCPKG_MANIFEST_MODE="$manifest_mode"
    )
else
    echo "warning: vcpkg toolchain not found; relying on system nlohmann_json/GTest" >&2
fi

printf '==> CTP bridge\n'
cmake "${CMAKE_ARGS[@]}" -DTQSDK_BUILD_TESTS="$([[ "$RUN_TESTS" == 1 ]] && echo ON || echo OFF)"
cmake --build "$BUILD_DIR" --target tqsdk_ctp_bridge -j "$JOBS"
if [[ "$RUN_TESTS" == "1" ]]; then
    cmake --build "$BUILD_DIR" -j "$JOBS"
    ctest --test-dir "$BUILD_DIR" --output-on-failure
fi

export TQSDK_CTP_BRIDGE_LIB_DIR="$BUILD_DIR"
printf '==> Rust workspace (%s)\n' "$PROFILE"
(cd "$ROOT" && cargo "${CARGO_ARGS[@]}")
if [[ "$RUN_TESTS" == "1" ]]; then
    CARGO_TEST_ARGS=(test --workspace)
    if [[ "$OFFLINE" == "1" ]]; then CARGO_TEST_ARGS+=(--offline); fi
    (cd "$ROOT" && cargo "${CARGO_TEST_ARGS[@]}")
fi

rm -rf "$OUT_DIR"
mkdir -p "$OUT_DIR/bin" "$OUT_DIR/lib" "$OUT_DIR/include/tqsdk"
for name in tqsdk-gw tqsdk-agent tqsdk-node tqsdk-archived tqsdk-archive-cli; do
    src="$ROOT/target/$PROFILE/$name"
    if [[ ! -x "$src" ]]; then
        echo "missing Rust binary: $src" >&2
        exit 1
    fi
    install -m 0755 "$src" "$OUT_DIR/bin/$name"
done
cp -a "$BUILD_DIR"/libtqsdk_ctp_bridge.so* "$OUT_DIR/lib/"
cp -a "$ROOT"/ctp/third_party/ctp/*.so "$OUT_DIR/lib/"
# CTP's published .so files have no SONAME and no "lib" prefix, while the
# bridge records the stable libthost* names. Provide both names in lib/.
ln -sfn thosttraderapi_se.so "$OUT_DIR/lib/libthosttraderapi_se.so"
ln -sfn thostmduserapi_se.so "$OUT_DIR/lib/libthostmduserapi_se.so"
install -m 0644 "$ROOT/ctp/include/tqsdk/ctp_bridge.h" "$OUT_DIR/include/tqsdk/ctp_bridge.h"

if command -v patchelf >/dev/null 2>&1; then
    for lib in "$OUT_DIR"/lib/libtqsdk_ctp_bridge.so.*; do
        patchelf --set-rpath '$ORIGIN' "$lib" 2>/dev/null || true
    done
fi

{
    echo "profile=$PROFILE"
    echo "build_dir=$BUILD_DIR"
    echo "ctp_bridge=$BUILD_DIR/libtqsdk_ctp_bridge.so"
    echo "rust_target=$ROOT/target/$PROFILE"
    git -C "$ROOT" rev-parse --short HEAD 2>/dev/null || true
} > "$OUT_DIR/build-info.txt"

printf '\nBackend built: %s\n' "$OUT_DIR"
printf 'Run with LD_LIBRARY_PATH or the installed RPATH:\n'
printf '  %s/bin/tqsdk-gw -c config\n' "$OUT_DIR"
printf '  %s/bin/tqsdk-node -c config\n' "$OUT_DIR"
