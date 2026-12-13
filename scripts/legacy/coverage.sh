#!/usr/bin/env bash
# Clang source-based coverage for the C++ core/apps.
#
#   TQSDK_COVERAGE_MIN=20 ./scripts/coverage.sh
#
# Uses a separate build dir and existing vcpkg installation when available.
# The threshold is line coverage; set TQSDK_COVERAGE_MIN=0 for report-only.
set -Eeuo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD="${TQSDK_COVERAGE_BUILD_DIR:-$ROOT/artifacts/coverage/build}"
LOG="${TQSDK_COVERAGE_LOG:-$ROOT/artifacts/coverage/coverage.log}"
MIN="${TQSDK_COVERAGE_MIN:-70}"
VCPKG_ROOT="${VCPKG_ROOT:-/home/hnlcf/dev/vcpkg}"
VCPKG_INSTALLED="${TQSDK_VCPKG_INSTALLED_DIR:-$ROOT/build-ui/vcpkg_installed}"
mkdir -p "$(dirname "$LOG")" "$BUILD"
exec >>"$LOG" 2>&1

if ! command -v llvm-cov >/dev/null || ! command -v llvm-profdata >/dev/null; then
    echo "llvm-cov/llvm-profdata missing" >&2
    exit 2
fi

VCPKG_ARGS=()
if [[ -d "$VCPKG_INSTALLED" ]]; then
    VCPKG_ARGS=(-DVCPKG_INSTALLED_DIR="$VCPKG_INSTALLED" -DVCPKG_MANIFEST_MODE=OFF)
fi

cmake -S "$ROOT" -B "$BUILD" -G Ninja \
    -DCMAKE_BUILD_TYPE=RelWithDebInfo \
    -DCMAKE_TOOLCHAIN_FILE="$VCPKG_ROOT/scripts/buildsystems/vcpkg.cmake" \
    -DVCPKG_MANIFEST_DIR="$ROOT/ci" \
    "${VCPKG_ARGS[@]}" \
    -DCMAKE_CXX_COMPILER=clang++ \
    -DCMAKE_CXX_FLAGS="-fprofile-instr-generate -fcoverage-mapping -g" \
    -DCMAKE_EXE_LINKER_FLAGS="-fprofile-instr-generate -fuse-ld=mold" \
    -DCMAKE_SHARED_LINKER_FLAGS="-fprofile-instr-generate -fuse-ld=mold" \
    -DTQSDK_ENABLE_CTP=ON \
    -DTQSDK_BUILD_TESTS=ON \
    -DTQSDK_BUILD_APPS=ON \
    -DTQSDK_BUILD_EXAMPLES=OFF
cmake --build "$BUILD" --target tqsdk_tests tqsdk-gw tqsdk-node tqsdk_backtest -j $(nproc)

rm -f "$BUILD"/*.profraw "$BUILD"/coverage.profdata "$BUILD"/coverage.json
LLVM_PROFILE_FILE="$BUILD/coverage-%p.profraw" \
    ctest --test-dir "$BUILD" -E 'PythonTests' --output-on-failure -j $(nproc)

mapfile -t PROFRAW < <(find "$BUILD" -maxdepth 1 -name 'coverage-*.profraw' -print)
if ((${#PROFRAW[@]} == 0)); then
    echo "no coverage profiles produced" >&2
    exit 1
fi
llvm-profdata merge -sparse "${PROFRAW[@]}" -o "$BUILD/coverage.profdata"

OBJECTS=("$BUILD/tqsdk_tests" "$BUILD/tqsdk-gw" "$BUILD/tqsdk-node")
while IFS= read -r lib; do
    OBJECTS+=("$lib")
done < <(find "$BUILD" -maxdepth 1 \( -name 'libtqsdk_core.so*' -o -name 'libtqsdk_ctp.so*' \) -type f -print | head -4)
ARGS=()
for obj in "${OBJECTS[@]}"; do
    ARGS+=(-object "$obj")
done
llvm-cov export -summary-only -instr-profile "$BUILD/coverage.profdata" "${ARGS[@]}" >"$BUILD/coverage.json"
python3 - "$BUILD/coverage.json" "$MIN" <<'PY'
import json
import sys
path, minimum = sys.argv[1], float(sys.argv[2])
data = json.load(open(path, encoding="utf-8"))
totals = data["data"][0]["totals"]
lines = totals["lines"]
percent = float(lines["percent"])
print(f"coverage: lines {lines['covered']}/{lines['count']} = {percent:.2f}% "
      f"(minimum {minimum:.2f}%)")
if percent < minimum:
    raise SystemExit(1)
PY
echo "coverage gate: PASS"
