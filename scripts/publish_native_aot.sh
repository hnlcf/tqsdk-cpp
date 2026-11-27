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
HOST_PROJECT="$ROOT/board/native/src/TqSdk.IndicatorHost/TqSdk.IndicatorHost.csproj"
HOST_OUT="$OUT/host"
COMPILER_PROJECT="$ROOT/board/native/src/TqSdk.Indicator.Compiler/TqSdk.Indicator.Compiler.csproj"
COMPILER_OUT="$HOST_OUT/compiler"
STRATEGY_PROJECT="$ROOT/board/native/src/TqSdk.StrategyHost/TqSdk.StrategyHost.csproj"
STRATEGY_OUT="$HOST_OUT/strategy"

mkdir -p "$OUT" "$HOST_OUT" "$COMPILER_OUT" "$STRATEGY_OUT"
dotnet publish "$PROJECT" \
    -c Release \
    -r "$RID" \
    --self-contained true \
    -p:TqSdkAot=true \
    -p:StripSymbols=true \
    -o "$OUT"

# The indicator host needs JIT to load F# plugin assemblies, so it is a
# separate self-contained (non-AOT) process next to the NativeAOT client.
dotnet publish "$HOST_PROJECT" \
    -c Release \
    -r "$RID" \
    --self-contained true \
    -p:PublishSingleFile=false \
    -p:DebugType=None \
    -o "$HOST_OUT"

# FSharp.Compiler.Service is only used by the import path; keep it out of
# the indicator host process and ship it as a separate tool.
dotnet publish "$COMPILER_PROJECT" \
    -c Release \
    -r "$RID" \
    --self-contained true \
    -p:PublishSingleFile=false \
    -p:DebugType=None \
    -o "$COMPILER_OUT"

# Strategy host is a separate process so strategy crashes cannot take down
# the chart/trading client or the indicator host.
dotnet publish "$STRATEGY_PROJECT" \
    -c Release \
    -r "$RID" \
    --self-contained true \
    -p:PublishSingleFile=false \
    -p:DebugType=None \
    -o "$STRATEGY_OUT"

echo "native AOT output: $OUT"
ls -lh "$OUT/TqSdk.Desktop" "$HOST_OUT/TqSdk.IndicatorHost" \
    "$COMPILER_OUT/TqSdk.Indicator.Compiler" "$STRATEGY_OUT/TqSdk.StrategyHost"
