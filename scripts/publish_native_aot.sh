#!/usr/bin/env bash
# Publish the native Avalonia client with .NET NativeAOT.
#
# Usage:
#   ./scripts/publish_native_aot.sh [linux-x64|linux-arm64] [output-dir]
#
# The resulting executable is self-contained and starts without the .NET JIT.
set -Eeuo pipefail

ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
RID=${1:-linux-x64}
OUT=${2:-$ROOT/artifacts/native-aot/$RID}
PROJECT="$ROOT/board/native/src/TqSdk.Desktop/TqSdk.Desktop.csproj"

mkdir -p "$OUT"
dotnet publish "$PROJECT" \
    -c Release \
    -r "$RID" \
    --self-contained true \
    -p:TqSdkAot=true \
    -p:StripSymbols=true \
    -o "$OUT"

echo "native AOT output: $OUT"
ls -lh "$OUT/TqSdk.Desktop"
