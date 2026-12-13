#!/usr/bin/env bash
# Generic sanitizer build/test driver. Wrappers select asan/tsan/ubsan.
#
# Offline mode:
#   TQSDK_VCPKG_INSTALLED_DIR=/path/to/build-ui/vcpkg_installed
# skips vcpkg manifest installation and reuses already-installed packages.
#
# PythonTests need the sanitizer runtime preloaded because ctypes loads the
# C++ shared library into an otherwise uninstrumented Python process. Set
# TQSDK_SANITIZER_PRELOAD to override auto-detection.
set -Eeuo pipefail

MODE="${1:?usage: sanitizer_job.sh asan|tsan|ubsan}"
case "$MODE" in
    asan) SAN_FLAG=address; RUNTIME=libclang_rt.asan.so; OPTIONS_NAME=ASAN_OPTIONS ;;
    tsan) SAN_FLAG=thread;   RUNTIME=libclang_rt.tsan.so; OPTIONS_NAME=TSAN_OPTIONS ;;
    ubsan) SAN_FLAG=undefined; RUNTIME=libclang_rt.ubsan_standalone.so; OPTIONS_NAME=UBSAN_OPTIONS ;;
    *) echo "unknown sanitizer mode: $MODE" >&2; exit 2 ;;
esac

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD_VAR="TQSDK_${MODE^^}_BUILD_DIR"
LOG_VAR="TQSDK_${MODE^^}_LOG"
BUILD="${!BUILD_VAR:-$ROOT/artifacts/$MODE/build}"
LOG="${!LOG_VAR:-$ROOT/artifacts/$MODE/$MODE.log}"
VCPKG_ROOT="${VCPKG_ROOT:-/home/hnlcf/dev/vcpkg}"
VCPKG_INSTALLED="${TQSDK_VCPKG_INSTALLED_DIR:-$ROOT/build-ui/vcpkg_installed}"
CXX="${TQSDK_SANITIZER_CXX:-clang++}"

mkdir -p "$(dirname "$LOG")" "$BUILD"
exec > >(tee -a "$LOG") 2>&1
echo "[$(date -Is)] $MODE build start root=$ROOT build=$BUILD"

if ! command -v cmake >/dev/null || ! command -v clang++ >/dev/null; then
    echo "cmake/clang++ missing"
    exit 2
fi

VCPKG_ARGS=()
if [[ -d "$VCPKG_INSTALLED" ]]; then
    VCPKG_ARGS=(-DVCPKG_INSTALLED_DIR="$VCPKG_INSTALLED" -DVCPKG_MANIFEST_MODE=OFF)
fi

# Optional ccache for CI: the instrumented build is the slowest job, and a
# typical commit only touches a few translation units.
LAUNCHER_ARGS=()
if [[ "${TQSDK_SANITIZER_CCACHE:-0}" == "1" ]] && command -v ccache >/dev/null 2>&1; then
    # ccache reports "Could not use precompiled header" for every translation
    # unit that consumes a PCH, so the cache only becomes effective once PCH is
    # disabled. It also stops the multi-GB PCH writes on the small CI disk.
    LAUNCHER_ARGS=(
        -DCMAKE_C_COMPILER_LAUNCHER=ccache
        -DCMAKE_CXX_COMPILER_LAUNCHER=ccache
        -DCMAKE_DISABLE_PRECOMPILE_HEADERS=ON
    )
    ccache --zero-stats >/dev/null 2>&1 || true
fi

cmake -S "$ROOT" -B "$BUILD" -G Ninja \
    -DCMAKE_BUILD_TYPE=RelWithDebInfo \
    -DCMAKE_TOOLCHAIN_FILE="$VCPKG_ROOT/scripts/buildsystems/vcpkg.cmake" \
    -DVCPKG_MANIFEST_DIR="$ROOT/ci" \
    "${VCPKG_ARGS[@]}" \
    "${LAUNCHER_ARGS[@]}" \
    -DCMAKE_CXX_COMPILER="$CXX" \
    -DCMAKE_CXX_FLAGS="-fsanitize=$SAN_FLAG -fno-omit-frame-pointer -g" \
    -DCMAKE_EXE_LINKER_FLAGS="-fsanitize=$SAN_FLAG -fuse-ld=mold" \
    -DCMAKE_SHARED_LINKER_FLAGS="-fuse-ld=mold" \
    -DTQSDK_ENABLE_CTP=${TQSDK_SANITIZER_CTP:-ON} \
    -DTQSDK_BUILD_TESTS=ON \
    -DTQSDK_BUILD_APPS=ON \
    -DTQSDK_BUILD_EXAMPLES=OFF
rc=$?
echo "configure_rc=$rc"
((rc == 0)) || exit "$rc"

# RelWithDebInfo objects plus DuckDB/vcpkg build data can exhaust the
# GitHub runner disk before ConfigPublishRegression installs its staging
# prefix. Drop vcpkg intermediates before the project build and object
# files after linking; both are disposable at those points.
cleanup_ci_disk() {
    echo "disk before cleanup"
    df -h "$BUILD" "$HOME"
    find "$BUILD" -type f \( -name '*.o' -o -name '*.obj' \) -delete
    # "blds" is the current vcpkg name for per-port build trees; older
    # releases used "buildtrees". Keep ~/.cache/vcpkg/archives: it is the
    # binary cache restored by actions/cache.
    rm -rf "$BUILD/vcpkg_installed/vcpkg/blds" \
        "$BUILD/vcpkg_installed/vcpkg/buildtrees" \
        "$BUILD/vcpkg_installed/vcpkg/packages" \
        "$VCPKG_ROOT/buildtrees" "$VCPKG_ROOT/packages" \
        "$VCPKG_ROOT/downloads"
    echo "disk after cleanup"
    df -h "$BUILD" "$HOME"
}
if [[ "${GITHUB_ACTIONS:-}" == "true" ]]; then
    cleanup_ci_disk
fi

cmake --build "$BUILD" --target tqsdk-gw tqsdk-node tqsdk-archived tqsdk-archive-cli tqsdk_tests tqsdk_backtest -j $(nproc)
rc=$?
echo "build_rc=$rc"
((rc == 0)) || exit "$rc"

if [[ "${GITHUB_ACTIONS:-}" == "true" ]]; then
    cleanup_ci_disk
fi

case "$MODE" in
    asan) SAN_OPTIONS="detect_leaks=1:halt_on_error=1:abort_on_error=1" ;;
    tsan) SAN_OPTIONS="halt_on_error=1:second_deadlock_stack=1" ;;
    ubsan) SAN_OPTIONS="halt_on_error=1:print_stacktrace=1" ;;
esac
export "$OPTIONS_NAME=$SAN_OPTIONS"

# C++ tests (including process/config tests). PythonTests is run separately
# with the sanitizer runtime preloaded.
ctest --test-dir "$BUILD" -E 'PythonTests' --output-on-failure
rc=$?
echo "${MODE}_ctest_rc=$rc"

is_elf() {
    [[ -f "$1" ]] || return 1
    local magic
    magic="$(dd if="$1" bs=1 count=4 2>/dev/null | od -An -tx1 | tr -d ' \n')"
    [[ "$magic" == "7f454c46" ]]
}

PRELOAD="${TQSDK_SANITIZER_PRELOAD:-}"
if [[ -n "$PRELOAD" ]] && ! is_elf "$PRELOAD"; then
    echo "ignoring non-ELF sanitizer preload: $PRELOAD"
    PRELOAD=""
fi
if [[ -z "$PRELOAD" ]] && [[ "$CXX" == *g++* || "$CXX" == *gcc* ]]; then
    candidate="$("$CXX" -print-file-name=libasan.so 2>/dev/null || true)"
    if is_elf "$candidate"; then
        PRELOAD="$candidate"
    fi
fi
if [[ -z "$PRELOAD" ]] && command -v clang++ >/dev/null 2>&1; then
    runtime_base="${RUNTIME%.so}"
    for candidate in "$(clang++ -print-resource-dir)"/lib/*/"${runtime_base}"*.so; do
        if is_elf "$candidate"; then
            PRELOAD="$candidate"
            break
        fi
    done
fi
if [[ -n "$PRELOAD" ]]; then
    PY_SAN_OPTIONS="$SAN_OPTIONS"
    if [[ "$MODE" == "asan" ]]; then
        # CPython intentionally keeps process-lifetime objects; LeakSanitizer
        # would report the interpreter itself. C++ ASan tests above still run
        # with leak detection enabled.
        PY_SAN_OPTIONS="detect_leaks=0:halt_on_error=1:abort_on_error=1"
    fi
    LD_PRELOAD="$PRELOAD" env "$OPTIONS_NAME=$PY_SAN_OPTIONS" \
        ctest --test-dir "$BUILD" -R 'PythonTests' --output-on-failure
    py_rc=$?
else
    echo "PythonTests skipped: $RUNTIME not found; set TQSDK_SANITIZER_PRELOAD"
    py_rc=0
fi
echo "python_ctest_rc=$py_rc"
if ((${#LAUNCHER_ARGS[@]} > 0)); then
    ccache --show-stats | sed -n '1,12p' || true
fi
if ((rc == 0)); then
    rc=$py_rc
fi
echo "[$(date -Is)] $MODE finished rc=$rc"
exit "$rc"
