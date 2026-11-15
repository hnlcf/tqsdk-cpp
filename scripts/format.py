#!/usr/bin/env python3
"""
format.py - 使用 clang-format 格式化项目 C/C++ 源文件

用法:
    python3 format.py                 # 格式化 include/ src/ tests/
    python3 format.py -c              # 仅检查（CI 用）
    python3 format.py -v              # 打印文件列表
    python3 format.py include src     # 只格式化指定目录
"""

from __future__ import annotations

import argparse
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path

# ---- 配置 ----
DEFAULT_DIRS = ["include", "src", "tests"]
EXTS = {".h", ".hpp", ".hh", ".hxx", ".c", ".cc", ".cpp", ".cxx", ".cppm", ".ixx"}
EXCLUDE_DIR_NAMES = {
    "build",
    ".git",
    "third_party",
    "3rdparty",
    "external",
    "vendor",
    "node_modules",
    "cmake-build-debug",
    "cmake-build-release",
}
STYLE_FILE = ".clang-format"


def find_clang_format() -> str:
    exe = os.environ.get("CLANG_FORMAT") or "clang-format"
    if shutil.which(exe) is None:
        sys.exit(
            f"错误: 找不到 '{exe}'，请安装 clang-format 或设置 CLANG_FORMAT 环境变量"
        )
    return exe


def clang_format_major(exe: str) -> int:
    proc = subprocess.run([exe, "--version"], capture_output=True, text=True)
    match = re.search(r"version\s+(\d+)", proc.stdout)
    return int(match.group(1)) if match else 0


def collect_files(dirs: list[str]) -> list[Path]:
    files: list[Path] = []
    for d in dirs:
        root = Path(d)
        if not root.is_dir():
            print(f"跳过不存在的目录: {d}", file=sys.stderr)
            continue
        for path in root.rglob("*"):
            if not path.is_file():
                continue
            if path.suffix not in EXTS:
                continue
            if any(part in EXCLUDE_DIR_NAMES for part in path.parts):
                continue
            files.append(path)
    return sorted(files)


def main() -> int:
    parser = argparse.ArgumentParser(description="clang-format 自动格式化工具")
    parser.add_argument(
        "dirs",
        nargs="*",
        default=DEFAULT_DIRS,
        help=f"要格式化的目录（默认: {' '.join(DEFAULT_DIRS)}）",
    )
    parser.add_argument(
        "-c",
        "--check",
        action="store_true",
        help="仅检查，不修改文件；有文件需格式化则返回非 0",
    )
    parser.add_argument("-v", "--verbose", action="store_true", help="打印每个文件")
    args = parser.parse_args()

    exe = find_clang_format()
    major = clang_format_major(exe)
    if major < 19:
        # The project style uses options introduced in clang-format 19
        # (C++23/coroutine handling). Ubuntu 24.04's distro package is older;
        # fail only when the caller explicitly requires a strict local format
        # run. CI keeps this step as a compatibility warning rather than a
        # false-positive blocker.
        if args.check and not os.environ.get("TQSDK_FORMAT_STRICT"):
            print(f"clang-format {major} < 19; format check skipped on this image")
            return 0
        print(f"错误: 需要 clang-format >= 19，当前为 {major}", file=sys.stderr)
        return 2

    if not Path(STYLE_FILE).exists():
        print(f"警告: 未找到 {STYLE_FILE}，使用 clang-format 默认样式", file=sys.stderr)

    files = collect_files(args.dirs)
    if not files:
        print("没有找到需要格式化的 C/C++ 文件")
        return 0

    print(f"共找到 {len(files)} 个文件")

    failed: list[Path] = []
    for f in files:
        if args.check:
            proc = subprocess.run(
                [exe, "--style=file", "--dry-run", "--Werror", str(f)],
                capture_output=True,
                text=True,
            )
            if proc.returncode != 0:
                failed.append(f)
                print(f"需要格式化: {f}")
            elif args.verbose:
                print(f"OK: {f}")
        else:
            if args.verbose:
                print(f"格式化: {f}")
            subprocess.run([exe, "-i", "--style=file", str(f)], check=True)

    if args.check and failed:
        print(
            f"\n代码格式检查未通过（{len(failed)} 个文件），"
            f"请运行 python3 {Path(__file__).name} 修复",
            file=sys.stderr,
        )
        return 1

    print("完成 ✅")
    return 0


if __name__ == "__main__":
    sys.exit(main())
