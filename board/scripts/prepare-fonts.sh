#!/usr/bin/env bash
# Regenerate Roboto + subset SimSun WOFF2 files for the board UI.
#
# SimSun is proprietary. Point TQSDK_SIMSUN_SOURCE at a legally obtained
# simsun.ttc; the generated asset is meant for local/packaged use. Roboto is
# Apache-2.0 and normally comes from /usr/share/fonts/google-roboto.
set -Eeuo pipefail

ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
SIMSUN=${TQSDK_SIMSUN_SOURCE:-}
ROBOTO_DIR=${TQSDK_ROBOTO_DIR:-/usr/share/fonts/google-roboto}

if [[ -z "$SIMSUN" ]]; then
    for candidate in \
        "$HOME/.var/app/com.valvesoftware.Steam/.local/share/Steam/steamapps/common/Proton - Experimental/files/share/fonts/simsun.ttc" \
        "$HOME/.local/share/fonts/simsun.ttc" \
        "/usr/share/fonts/simsun.ttc"; do
        if [[ -f "$candidate" ]]; then
            SIMSUN=$candidate
            break
        fi
    done
fi
[[ -f "$SIMSUN" ]] || {
    echo "set TQSDK_SIMSUN_SOURCE to a legally obtained simsun.ttc" >&2
    exit 2
}
[[ -d "$ROBOTO_DIR" ]] || {
    echo "Roboto directory not found: $ROBOTO_DIR" >&2
    exit 2
}

if command -v uv >/dev/null 2>&1; then
    uv tool run --from fonttools --with brotli python \
        "$ROOT/scripts/generate-fonts.py" --simsun "$SIMSUN" --roboto-dir "$ROBOTO_DIR"
else
    python3 "$ROOT/scripts/generate-fonts.py" --simsun "$SIMSUN" --roboto-dir "$ROBOTO_DIR"
fi
