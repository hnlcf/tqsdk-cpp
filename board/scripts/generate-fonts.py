#!/usr/bin/env python3
"""Generate the two board font families as small WOFF2 assets.

Roboto is converted from the locally installed Apache-2.0 package. SimSun is a
proprietary Microsoft font: pass a legally obtained TTC with --simsun. The
subset covers GB2312, ASCII, punctuation and every non-ASCII character currently
present in board/apps/web/src so the UI does not lose glyphs at runtime.
"""

from __future__ import annotations

import argparse
from pathlib import Path

from fontTools import subset
from fontTools.ttLib import TTFont


def charset(root: Path) -> str:
    chars: set[str] = set()
    for b1 in range(0xA1, 0xF8):
        for b2 in range(0xA1, 0xFF):
            try:
                chars.add(bytes([b1, b2]).decode("gb2312"))
            except UnicodeDecodeError:
                pass
    for start, end in [
        (0x20, 0x7E),
        (0x2000, 0x206F),
        (0x3000, 0x303F),
        (0xFF00, 0xFFEF),
        (0x2190, 0x21FF),
        (0x25A0, 0x25FF),
    ]:
        chars.update(chr(cp) for cp in range(start, end + 1))
    web_src = root / "apps/web/src"
    for path in web_src.rglob("*"):
        if path.suffix in {".tsx", ".ts", ".html"} and path.is_file():
            chars.update(ch for ch in path.read_text(errors="ignore") if ord(ch) > 0x7F)
    return "".join(sorted(chars))


def convert_roboto(source_dir: Path, out_dir: Path) -> None:
    for weight in ("Regular", "Medium", "Bold"):
        source = source_dir / f"Roboto-{weight}.ttf"
        if not source.is_file():
            raise SystemExit(f"missing Roboto source: {source}")
        font = TTFont(source)
        font.flavor = "woff2"
        target = out_dir / f"roboto-{weight.lower()}.woff2"
        font.save(target)
        print(f"wrote {target} ({target.stat().st_size // 1024} KiB)")


def convert_simsun(source: Path, out_dir: Path, text: str) -> None:
    if not source.is_file():
        raise SystemExit(f"missing SimSun source: {source}")
    # TTC contains SimSun and NSimSun. Face 0 is SimSun.
    font = TTFont(source, fontNumber=0)
    options = subset.Options()
    options.flavor = "woff2"
    options.layout_features = ["*"]
    options.name_IDs = ["*"]
    options.name_languages = ["*"]
    subsetter = subset.Subsetter(options=options)
    subsetter.populate(text=text)
    subsetter.subset(font)
    target = out_dir / "simsun.woff2"
    font.flavor = "woff2"
    font.save(target)
    print(f"wrote {target} ({target.stat().st_size // 1024} KiB)")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--simsun", type=Path, required=True)
    parser.add_argument("--roboto-dir", type=Path, default=Path("/usr/share/fonts/google-roboto"))
    parser.add_argument("--out", type=Path, default=Path(__file__).resolve().parents[1] / "apps/web/public/fonts")
    args = parser.parse_args()
    board = Path(__file__).resolve().parents[1]
    args.out.mkdir(parents=True, exist_ok=True)
    convert_roboto(args.roboto_dir, args.out)
    convert_simsun(args.simsun, args.out, charset(board))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
