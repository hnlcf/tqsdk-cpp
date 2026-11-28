#!/usr/bin/env bash
# Build a release tree and Debian/RPM packages.
#
# Typical release host:
#   VCPKG_ROOT=/opt/vcpkg pnpm --dir board install --frozen-lockfile
#   VCPKG_ROOT=/opt/vcpkg ./scripts/package_release.sh
#
# Useful overrides:
#   TQSDK_PACKAGE_BUILD_DIR=build-package
#   TQSDK_PACKAGE_OUTPUT_DIR=dist
#   TQSDK_RPMBUILD=/usr/bin/rpmbuild
set -Eeuo pipefail

ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
BUILD=${TQSDK_PACKAGE_BUILD_DIR:-"$ROOT/build-package"}
OUT=${TQSDK_PACKAGE_OUTPUT_DIR:-"$ROOT/dist"}
FORMATS=${TQSDK_PACKAGE_FORMATS:-"deb,rpm,tgz,container"}
VERSION_OVERRIDE=""
SKIP_BUILD=0
SKIP_WEB=0
ARCH=$(uname -m)
DEB_ARCH=""
RPM_ARCH=""

usage() {
    sed -n '2,16p' "$0" | sed 's/^# \{0,1\}//'
}

while [[ $# -gt 0 ]]; do
    case "$1" in
    --build-dir) BUILD=$2; shift 2 ;;
    --output-dir) OUT=$2; shift 2 ;;
    --version) VERSION_OVERRIDE=$2; shift 2 ;;
    --formats) FORMATS=$2; shift 2 ;;
    --skip-build) SKIP_BUILD=1; shift ;;
    --skip-web) SKIP_WEB=1; shift ;;
    --arch) ARCH=$2; shift 2 ;;
    -h|--help) usage; exit 0 ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
    esac
done

case "$ARCH" in
x86_64|amd64) DEB_ARCH=amd64; RPM_ARCH=x86_64 ;;
aarch64|arm64) DEB_ARCH=arm64; RPM_ARCH=aarch64 ;;
*) DEB_ARCH=$ARCH; RPM_ARCH=$ARCH ;;
esac

mkdir -p "$OUT"
# rpmbuild %install runs from a temporary directory; make every path passed to
# stages/specs absolute so a relative TQSDK_PACKAGE_OUTPUT_DIR works in CI.
OUT=$(cd "$OUT" && pwd)
VERSION=$VERSION_OVERRIDE
if [[ -z "$VERSION" ]]; then
    VERSION=$(sed -n 's/.*kVersionString.*"\([^"]*\)".*/\1/p' \
        "$BUILD/generated/tqsdk/version.h" 2>/dev/null | head -1 || true)
fi
if [[ -z "$VERSION" ]]; then
    VERSION=$(sed -n 's/^project(tqsdk_cpp VERSION \([^ ]*\).*/\1/p' \
        "$ROOT/CMakeLists.txt" | head -1)
fi
[[ -n "$VERSION" ]] || {
    echo "cannot determine version; pass --version or configure/build first" >&2
    exit 2
}

# Release tags may carry a pre-release suffix (v0.4.2-rc1 -> 0.4.2-rc1). Neither
# Debian nor RPM allows a '-' inside the upstream version, so map the suffix to
# the native spelling while keeping the ordering of the final release:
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
# PEP 440 has no '-rc1' form; setuptools normalizes 0.4.2rc1 to the same thing.
PEP440_VERSION=${VERSION//-/}
# GitHub release assets replace '~' with '.', which would break the generated
# SHA256SUMS once downloaded. Keep '~' in the deb control Version (correct
# dpkg ordering) but spell it '.' in the file name so the uploaded asset name
# still matches the manifest.
DEB_FILE_VERSION=${DEB_VERSION//\~/.}

if (( ! SKIP_BUILD )); then
    if [[ ! -f "$BUILD/CMakeCache.txt" ]]; then
        [[ -n "${VCPKG_ROOT:-}" ]] || {
            echo "fresh build needs VCPKG_ROOT (or preconfigure $BUILD)" >&2
            exit 2
        }
        cmake -S "$ROOT" -B "$BUILD" -G Ninja \
            -DCMAKE_BUILD_TYPE=Release \
            -DCMAKE_CXX_COMPILER="${TQSDK_CXX_COMPILER:-g++-14}" \
            -DCMAKE_TOOLCHAIN_FILE="$VCPKG_ROOT/scripts/buildsystems/vcpkg.cmake" \
            -DTQSDK_ENABLE_CTP=ON \
            -DTQSDK_BUILD_TESTS=OFF \
            -DTQSDK_BUILD_APPS=ON
    fi
    cmake --build "$BUILD" --target tqsdk-gw tqsdk-node tqsdk-archived tqsdk-archive-cli tqsdk_backtest tqsdk_core -j "${TQSDK_PACKAGE_JOBS:-4}"
fi

if (( ! SKIP_WEB )); then
    if [[ ! -d "$ROOT/board/node_modules" ]]; then
        pnpm --dir "$ROOT/board" install --frozen-lockfile
    fi
    VITE_API_BASE="${VITE_API_BASE:-/api}" pnpm --dir "$ROOT/board" build
fi
[[ -f "$ROOT/board/apps/web/dist/index.html" ]] || {
    echo "board/apps/web/dist/index.html missing; run without --skip-web" >&2
    exit 2
}

STAGE="$OUT/stage/tqsdk-$VERSION"
rm -rf "$STAGE"
mkdir -p "$STAGE"
# C++ runtime, headers and CMake exports live under one stable root so the
# server layout is independent of the distribution prefix policy.
DESTDIR="$STAGE" cmake --install "$BUILD" --prefix /opt/tqsdk-cpp

# The full staging tree is used by the container image. Package-specific
# runtime/app/libs/dev trees are split below.

# Static web terminal. The board tree is deliberately separate from the C++
# runtime: /opt/tqsdk-cpp and /opt/tqsdk-board can be mounted or upgraded alone.
mkdir -p "$STAGE/opt/tqsdk-board/web"
cp -a "$ROOT/board/apps/web/dist/." "$STAGE/opt/tqsdk-board/web/"

# Package-specific systemd units.
mkdir -p "$STAGE/usr/lib/systemd/system"
for unit in tqsdk-gw.service tqsdk-node.service tqsdk.target \
            tqsdk-archived.service tqsdk-archive-daily.service tqsdk-archive-daily.timer; do
    install -m 0644 "$ROOT/deploy/systemd/$unit" "$STAGE/usr/lib/systemd/system/$unit"
done

mkdir -p "$STAGE/etc/tqsdk/shared" "$STAGE/etc/tqsdk/ipc"
install -m 0644 "$ROOT/config/gw.toml" "$STAGE/etc/tqsdk/gw.toml.example"
install -m 0644 "$ROOT/config/node.toml" "$STAGE/etc/tqsdk/node.toml.example"
install -m 0644 "$ROOT/config/archive.toml.example" "$STAGE/etc/tqsdk/archive.toml.example"
for shared in "$ROOT"/config/shared/*.toml; do
    case "$shared" in
        *.real.toml) continue ;;
    esac
    install -m 0644 "$shared" "$STAGE/etc/tqsdk/shared/"
done
for ipc in "$ROOT"/config/ipc/*.toml; do
    install -m 0644 "$ipc" "$STAGE/etc/tqsdk/ipc/"
done
# Defense in depth: never ship local credential-bearing configs.
find "$STAGE/etc/tqsdk" -type f -name '*.real.toml' -delete
install -m 0640 "$ROOT/deploy/systemd/tqsdk.env.example" "$STAGE/etc/tqsdk/tqsdk.env.example"

mkdir -p "$STAGE/opt/tqsdk-cpp/share/examples/caddy"
mkdir -p "$STAGE/opt/tqsdk-cpp/share/examples/nginx"
install -m 0644 "$ROOT/deploy/caddy/Caddyfile" "$STAGE/opt/tqsdk-cpp/share/examples/caddy/Caddyfile"
install -m 0644 "$ROOT/deploy/nginx/tqsdk.conf" "$STAGE/opt/tqsdk-cpp/share/examples/nginx/tqsdk.conf"

# Keep deployment docs available even if the CMake install list changes.
mkdir -p "$STAGE/opt/tqsdk-cpp/share/doc/tqsdk" "$STAGE/opt/tqsdk-board/docs"
cp -a "$ROOT/README.md" "$STAGE/opt/tqsdk-cpp/share/doc/tqsdk/"
cp -a "$ROOT/docs/." "$STAGE/opt/tqsdk-cpp/share/doc/tqsdk/"
cp -a "$ROOT/board/docs/." "$STAGE/opt/tqsdk-board/docs/"

# A stable manifest is useful for release review.
(
    cd "$STAGE"
    find . -type f -o -type l | sort >.package-files
)
mv "$STAGE/.package-files" "$OUT/tqsdk-$VERSION.files.txt"

# Split the install tree into installable components.
RUNTIME_STAGE="$OUT/stage/tqsdk-runtime-$VERSION"
APP_STAGE="$OUT/stage/tqsdk-app-$VERSION"
LIBS_STAGE="$OUT/stage/tqsdk-libs-$VERSION"
DEV_STAGE="$OUT/stage/tqsdk-dev-$VERSION"
rm -rf "$RUNTIME_STAGE" "$APP_STAGE" "$LIBS_STAGE" "$DEV_STAGE"
cp -a "$STAGE" "$RUNTIME_STAGE"
rm -rf "$RUNTIME_STAGE/opt/tqsdk-cpp/include" "$RUNTIME_STAGE/opt/tqsdk-cpp/lib/cmake"
cp -a "$RUNTIME_STAGE" "$APP_STAGE"
find "$APP_STAGE/opt/tqsdk-cpp/lib" -maxdepth 1 \( -name 'libtqsdk*' -o -name 'libthost*' \) -delete 2>/dev/null || true

mkdir -p "$LIBS_STAGE/opt/tqsdk-cpp/lib"
if [[ -d "$STAGE/opt/tqsdk-cpp/lib" ]]; then
    find "$STAGE/opt/tqsdk-cpp/lib" -maxdepth 1 \( -name 'libtqsdk*' -o -name 'libthost*' \) -exec cp -a -t "$LIBS_STAGE/opt/tqsdk-cpp/lib" {} +
fi

mkdir -p "$DEV_STAGE/opt/tqsdk-cpp"
if [[ -d "$STAGE/opt/tqsdk-cpp/include" ]]; then
    cp -a "$STAGE/opt/tqsdk-cpp/include" "$DEV_STAGE/opt/tqsdk-cpp/"
fi
mkdir -p "$DEV_STAGE/opt/tqsdk-cpp/lib"
if [[ -d "$STAGE/opt/tqsdk-cpp/lib/cmake" ]]; then
    cp -a "$STAGE/opt/tqsdk-cpp/lib/cmake" "$DEV_STAGE/opt/tqsdk-cpp/lib/"
fi

TGZ="$OUT/tqsdk-$VERSION-linux-$RPM_ARCH.tar.gz"
LIBS_TGZ="$OUT/tqsdk-libs-$VERSION-linux-$RPM_ARCH.tar.gz"
DEV_TGZ="$OUT/tqsdk-dev-$VERSION-linux-$RPM_ARCH.tar.gz"
tar -C "$RUNTIME_STAGE" -czf "$TGZ" .
tar -C "$LIBS_STAGE" -czf "$LIBS_TGZ" .
tar -C "$DEV_STAGE" -czf "$DEV_TGZ" .

IFS=',' read -r -a REQUESTED <<<"$FORMATS"
for format in "${REQUESTED[@]}"; do
    case "$format" in
    tgz)
        echo "built $TGZ"
        echo "built $LIBS_TGZ"
        echo "built $DEV_TGZ"
        ;;
    deb)
        python3 "$ROOT/scripts/package_deb.py" \
            --stage "$APP_STAGE" \
            --output "$OUT/tqsdk_${DEB_FILE_VERSION}_${DEB_ARCH}.deb" \
            --name tqsdk \
            --version "$DEB_VERSION" \
            --architecture "$DEB_ARCH" \
            --depends "tqsdk-libs (= ${DEB_VERSION}-1), libc6, libstdc++6, libgcc-s1, passwd" \
            --postinst "$ROOT/deploy/package/postinst.sh"
        python3 "$ROOT/scripts/package_deb.py" \
            --stage "$LIBS_STAGE" \
            --output "$OUT/tqsdk-libs_${DEB_FILE_VERSION}_${DEB_ARCH}.deb" \
            --name tqsdk-libs \
            --version "$DEB_VERSION" \
            --architecture "$DEB_ARCH" \
            --depends "libc6, libstdc++6, libgcc-s1" \
            --description "TQSDK shared runtime libraries" \
            --description-body " Shared core/backtest libraries, optional CTP gateway library and CTP runtime." \
            --allow-no-node
        python3 "$ROOT/scripts/package_deb.py" \
            --stage "$DEV_STAGE" \
            --output "$OUT/tqsdk-dev_${DEB_FILE_VERSION}_${DEB_ARCH}.deb" \
            --name tqsdk-dev \
            --version "$DEB_VERSION" \
            --architecture "$DEB_ARCH" \
            --depends "tqsdk-libs (= ${DEB_VERSION}-1)" \
            --description "TQSDK C++ development headers and CMake exports" \
            --description-body " Headers, CTP SDK headers and CMake package exports." \
            --allow-no-node
        ;;
    rpm)
        "$ROOT/scripts/package_rpm.sh" "$APP_STAGE" "$OUT" "$VERSION_BASE" "$RPM_ARCH" tqsdk.spec.in "$RPM_RELEASE"
        "$ROOT/scripts/package_rpm.sh" "$LIBS_STAGE" "$OUT" "$VERSION_BASE" "$RPM_ARCH" tqsdk-libs.spec.in "$RPM_RELEASE"
        "$ROOT/scripts/package_rpm.sh" "$DEV_STAGE" "$OUT" "$VERSION_BASE" "$RPM_ARCH" tqsdk-devel.spec.in "$RPM_RELEASE"
        ;;
    container)
        ENGINE=${TQSDK_CONTAINER_ENGINE:-}
        if [[ -z "$ENGINE" ]]; then
            if command -v podman >/dev/null 2>&1; then ENGINE=podman; else ENGINE=docker; fi
        fi
        REL_OUT=$(realpath --relative-to="$ROOT" "$OUT")
        "$ROOT/scripts/build_container.sh" \
            --engine "$ENGINE" \
            --image "tqsdk:$VERSION" \
            --version "$VERSION" \
            --release-dir "$REL_OUT/stage/tqsdk-$VERSION" \
            --archive "$OUT/tqsdk-image-$VERSION-$ARCH.tar.gz"
        ;;
    *)
        echo "unsupported package format: $format" >&2
        exit 2
        ;;
    esac
done

# Optional Python wheel (uv is the project's Python environment manager).
# The wheel version must follow the release tag, so build from a scratch copy of
# the project with pyproject.toml rewritten to $PEP440_VERSION; the working tree
# keeps the version of the last release.
if command -v uv >/dev/null 2>&1 && [[ -f "$ROOT/pyproject.toml" ]]; then
    WHEEL_SRC="$OUT/stage/python-$VERSION"
    rm -rf "$WHEEL_SRC"
    mkdir -p "$WHEEL_SRC/docs"
    cp -a "$ROOT/pyproject.toml" "$WHEEL_SRC/"
    cp -a "$ROOT/python" "$WHEEL_SRC/"
    cp -a "$ROOT/docs/PYTHON_LIBRARY.md" "$WHEEL_SRC/docs/"
    python3 - "$WHEEL_SRC/pyproject.toml" "$PEP440_VERSION" <<'PY'
import re
import sys

path, version = sys.argv[1], sys.argv[2]
text = open(path).read()
text, count = re.subn(r'(?m)^version = ".*"$', f'version = "{version}"', text, count=1)
if count != 1:
    raise SystemExit(f"cannot set version in {path}")
open(path, "w").write(text)
PY
    (cd "$WHEEL_SRC" && uv build --wheel --out-dir "$OUT" >/dev/null)
    echo "built Python wheel(s) in $OUT"
fi

# Release checksum manifest.
: >"$OUT/SHA256SUMS"
for file in "$OUT"/tqsdk*.deb "$OUT"/tqsdk-*.rpm "$OUT"/tqsdk-*.tar.gz "$OUT"/*.whl; do
    [[ -f "$file" ]] || continue
    (cd "$OUT" && sha256sum "$(basename "$file")") >>"$OUT/SHA256SUMS"
done
echo "built $OUT/SHA256SUMS"

echo "release staging: $STAGE"
echo "release output:   $OUT"
