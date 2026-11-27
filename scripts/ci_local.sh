#!/usr/bin/env bash
# Local CI entrypoint: compile, C++/native tests, board checks, optionally sanitizers.
#
#   ./scripts/ci_local.sh
#   ./scripts/ci_local.sh --no-native
#   ./scripts/ci_local.sh --native-aot
#   ./scripts/ci_local.sh --asan
#   ./scripts/ci_local.sh --tsan
#   ./scripts/ci_local.sh --ubsan
#   ./scripts/ci_local.sh --e2e
#   ./scripts/ci_local.sh --asan --tsan --ubsan
#
# Native checks need .NET SDK 10; CI runners can call the same script after
# installing cmake/vcpkg/pnpm/dotnet.

set -Eeuo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD_DIR="${TQSDK_CI_BUILD_DIR:-$ROOT/build-ui}"
RUN_ASAN=0
RUN_TSAN=0
RUN_UBSAN=0
RUN_E2E=0
RUN_NATIVE=1
RUN_NATIVE_AOT=0

while [[ $# -gt 0 ]]; do
    case "$1" in
    --asan) RUN_ASAN=1; shift ;;
    --tsan) RUN_TSAN=1; shift ;;
    --ubsan) RUN_UBSAN=1; shift ;;
    --e2e) RUN_E2E=1; shift ;;
    --no-native) RUN_NATIVE=0; shift ;;
    --native-aot) RUN_NATIVE=1; RUN_NATIVE_AOT=1; shift ;;
    -h|--help)
        sed -n '2,14p' "$0" | sed 's/^# \{0,1\}//'
        exit 0
        ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
    esac
done

echo "== format =="
python3 "$ROOT/scripts/format.py" -c

echo "== build =="
cmake --build "$BUILD_DIR" --target tqsdk_tests tqsdk-gw tqsdk-node tqsdk-archived tqsdk-archive-cli tqsdk_backtest -j $(nproc)

echo "== C++ tests =="
ctest --test-dir "$BUILD_DIR" --output-on-failure -j $(nproc)

echo "== board =="
(
    cd "$ROOT/board"
    pnpm typecheck
    pnpm test
    pnpm build
)
node "$ROOT/scripts/check_wasm_plugins.mjs"
"$ROOT/scripts/verify_deploy.sh"

if (( RUN_NATIVE )); then
    echo "== native =="
    if ! command -v dotnet >/dev/null 2>&1; then
        echo "dotnet SDK 10 is required; install it or pass --no-native" >&2
        exit 1
    fi
    (
        cd "$ROOT/board/native"
        dotnet restore TqSdk.Board.Native.slnx
        dotnet format TqSdk.Board.Native.slnx --verify-no-changes --no-restore
        dotnet build TqSdk.Board.Native.slnx -c Release --no-restore
        dotnet test TqSdk.Board.Native.slnx -c Release --no-build --no-restore \
            --filter "Category!=Performance"
        dotnet test TqSdk.Board.Native.slnx -c Release --no-build --no-restore \
            --filter "Category=Performance" \
            || echo "warning: native performance tests are advisory" >&2
    )
    if (( RUN_NATIVE_AOT )); then
        echo "== native AOT =="
        "$ROOT/scripts/publish_native_aot.sh" linux-x64 "$ROOT/artifacts/native-aot/linux-x64"
        test -x "$ROOT/artifacts/native-aot/linux-x64/TqSdk.Desktop"
        test -x "$ROOT/artifacts/native-aot/linux-x64/host/TqSdk.IndicatorHost"
        test -x "$ROOT/artifacts/native-aot/linux-x64/host/compiler/TqSdk.Indicator.Compiler"
    fi
fi

if (( RUN_ASAN )); then
    echo "== ASan =="
    "$ROOT/scripts/asan_job.sh"
fi
if (( RUN_TSAN )); then
    echo "== TSan =="
    "$ROOT/scripts/tsan_job.sh"
fi
if (( RUN_UBSAN )); then
    echo "== UBSan =="
    "$ROOT/scripts/ubsan_job.sh"
fi
if (( RUN_E2E )); then
    echo "== Playwright E2E =="
    (cd "$ROOT/board" && pnpm e2e)
fi

echo "ci_local: PASS"
