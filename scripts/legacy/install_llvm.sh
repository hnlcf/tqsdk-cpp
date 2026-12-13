#!/usr/bin/env bash
# Install a current LLVM/Clang toolchain on Ubuntu 24.04 runners.
#
#   ./scripts/install_llvm.sh 21
#
# apt.llvm.org provides versioned packages that are newer than Ubuntu's
# default clang-18, which is too old for the project's C++23 style/tooling.
set -Eeuo pipefail

VERSION="${1:-21}"
if ! [[ "$VERSION" =~ ^[0-9]+$ ]]; then
    echo "usage: $0 <llvm-major-version>" >&2
    exit 2
fi

sudo apt-get update
sudo apt-get install -y wget gnupg lsb-release software-properties-common

LLVM_SCRIPT="$(mktemp)"
trap 'rm -f "$LLVM_SCRIPT"' EXIT
wget -q https://apt.llvm.org/llvm.sh -O "$LLVM_SCRIPT"
chmod +x "$LLVM_SCRIPT"
sudo "$LLVM_SCRIPT" "$VERSION"

sudo apt-get install -y \
    "clang-$VERSION" \
    "clang-tidy-$VERSION" \
    "clang-format-$VERSION" \
    "lld-$VERSION" \
    "libclang-rt-$VERSION-dev"

echo "installed LLVM $VERSION:"
"clang++-$VERSION" --version | head -1
"clang-tidy-$VERSION" --version | head -1
"clang-format-$VERSION" --version | head -1
