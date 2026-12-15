#!/usr/bin/env python3
"""Checksum, verify and optionally copy a TQSDK archive backup offsite.

The archive backup is a DuckDB `EXPORT DATABASE` directory containing
schema.sql/load.sql and parquet files. This helper writes or validates a
`SHA256SUMS` manifest, verifies it after copying, and supports:

  * local/NAS offsite directories via --offsite-dir
  * rclone remotes via --rclone-remote (sync + rclone check)
  * optional offline DuckDB restore validation via --verify-restore

All operations are conservative and report a JSON summary.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import shutil
import subprocess
import tempfile
from pathlib import Path
from typing import Any

MANIFEST_NAME = "SHA256SUMS"


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--home",
        default=os.environ.get("TQSDK_HOME", "/home/hnlcf/Applications/tqsdk"),
    )
    parser.add_argument("--backup", help="specific backup directory (default: newest backup_*)")
    parser.add_argument(
        "--offsite-dir",
        default=os.environ.get("TQSDK_BACKUP_OFFSITE_DIR", ""),
        help="local/NAS offsite directory",
    )
    parser.add_argument(
        "--offsite-keep",
        type=int,
        default=int(os.environ.get("TQSDK_BACKUP_OFFSITE_KEEP", "2")),
    )
    parser.add_argument(
        "--rclone-remote",
        default=os.environ.get("TQSDK_BACKUP_RCLONE_REMOTE", ""),
        help="rclone destination such as onedrive:tqsdk/backups",
    )
    parser.add_argument("--rclone-bin", default=os.environ.get("RCLONE_BIN", "rclone"))
    parser.add_argument("--verify-only", action="store_true", help="require an existing manifest")
    parser.add_argument(
        "--verify-restore",
        action="store_true",
        help="run archive-cli restore into a temporary DuckDB file",
    )
    parser.add_argument(
        "--archive-cli",
        default=os.environ.get("TQSDK_ARCHIVE_CLI", ""),
        help="tqsdk-archive-cli path for --verify-restore",
    )
    parser.add_argument("--dry-run", action="store_true")
    return parser.parse_args()


def resolve_backup(home: Path, explicit: str | None) -> Path:
    if explicit:
        backup = Path(explicit).expanduser().resolve()
        if not backup.is_dir():
            raise ValueError(f"backup directory not found: {backup}")
        return backup
    base = home / "archive" / "backups"
    if not base.is_dir():
        raise ValueError(f"backup directory not found: {base}")
    candidates = [
        path
        for path in base.iterdir()
        if path.is_dir() and not path.is_symlink() and path.name.startswith("backup_")
    ]
    if not candidates:
        raise ValueError(f"no backup_* directories under {base}")
    # Backup names embed the creation timestamp; prefer the newest name so
    # writing SHA256SUMS (which updates directory mtime) cannot re-select an
    # older backup on the next run.
    candidates.sort(key=lambda path: (path.name, path.stat().st_mtime), reverse=True)
    return candidates[0].resolve()


def backup_files(backup: Path) -> list[Path]:
    files: list[Path] = []
    for path in backup.rglob("*"):
        if path.is_symlink() or not path.is_file():
            continue
        rel = path.relative_to(backup)
        if rel.as_posix() == MANIFEST_NAME:
            continue
        if any(part.startswith(".") for part in rel.parts):
            continue
        if path.name.endswith((".tmp", ".part")):
            continue
        files.append(path)
    files.sort(key=lambda path: path.relative_to(backup).as_posix())
    return files


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        while True:
            chunk = handle.read(1024 * 1024)
            if not chunk:
                break
            digest.update(chunk)
    return digest.hexdigest()


def render_manifest(backup: Path, files: list[Path]) -> str:
    lines = []
    for path in files:
        rel = path.relative_to(backup).as_posix()
        lines.append(f"{sha256_file(path)}  {rel}")
    return "\n".join(lines) + ("\n" if lines else "")


def parse_manifest(text: str) -> dict[str, str]:
    entries: dict[str, str] = {}
    for line in text.splitlines():
        line = line.strip()
        if not line:
            continue
        parts = line.split("  ", 1)
        if len(parts) != 2 or len(parts[0]) != 64:
            raise ValueError(f"malformed manifest line: {line!r}")
        digest, rel = parts
        if any(ch not in "0123456789abcdef" for ch in digest.lower()):
            raise ValueError(f"malformed manifest digest: {digest!r}")
        entries[rel] = digest.lower()
    return entries


def validate_backup_layout(backup: Path, files: list[Path]) -> None:
    names = {path.relative_to(backup).as_posix() for path in files}
    for required in ("schema.sql", "load.sql"):
        if required not in names:
            raise ValueError(f"backup {backup} is missing {required}")
    if not any(name.endswith(".parquet") for name in names):
        raise ValueError(f"backup {backup} contains no parquet export files")


def verify_manifest(backup: Path, manifest: dict[str, str]) -> None:
    files = backup_files(backup)
    actual = {path.relative_to(backup).as_posix(): path for path in files}
    missing = sorted(set(manifest) - set(actual))
    extra = sorted(set(actual) - set(manifest))
    if missing:
        raise ValueError(f"manifest lists missing files: {', '.join(missing)}")
    if extra:
        raise ValueError(f"backup contains files not listed in manifest: {', '.join(extra)}")
    for rel, expected in sorted(manifest.items()):
        digest = sha256_file(actual[rel])
        if digest != expected:
            raise ValueError(f"checksum mismatch for {rel}: expected {expected}, got {digest}")


def ensure_manifest(backup: Path, verify_only: bool, dry_run: bool) -> dict[str, Any]:
    files = backup_files(backup)
    validate_backup_layout(backup, files)
    manifest_path = backup / MANIFEST_NAME
    computed_text = render_manifest(backup, files)
    computed = parse_manifest(computed_text)
    result: dict[str, Any] = {
        "files": len(files),
        "bytes": sum(path.stat().st_size for path in files),
        "created": False,
        "verified": False,
    }
    if manifest_path.exists():
        existing = parse_manifest(manifest_path.read_text(encoding="utf-8"))
        verify_manifest(backup, existing)
        if existing != computed:
            raise ValueError("manifest does not match current backup content")
        result["verified"] = True
        return result
    if verify_only:
        raise ValueError(f"manifest missing (verify-only): {manifest_path}")
    if not dry_run:
        temp = backup / f".{MANIFEST_NAME}.tmp-{os.getpid()}"
        temp.write_text(computed_text, encoding="utf-8")
        os.replace(temp, manifest_path)
    result["created"] = True
    result["verified"] = not dry_run
    return result


def prune_offsite(base: Path, keep: int, current: str, dry_run: bool) -> list[str]:
    entries = [
        path
        for path in base.iterdir()
        if path.is_dir() and not path.is_symlink() and path.name.startswith("backup_")
    ]
    entries.sort(key=lambda path: (path.stat().st_mtime, path.name), reverse=True)
    removed: list[str] = []
    for index, path in enumerate(entries):
        if path.name == current:
            continue
        if index < max(1, keep):
            continue
        removed.append(str(path))
        if not dry_run:
            shutil.rmtree(path)
    return removed


def copy_local_offsite(
    backup: Path,
    offsite_dir: Path,
    keep: int,
    dry_run: bool,
) -> dict[str, Any]:
    destination = offsite_dir / backup.name
    if dry_run:
        return {"destination": str(destination), "verified": False, "dry_run": True}
    offsite_dir.mkdir(parents=True, exist_ok=True)
    temp = offsite_dir / f".{backup.name}.tmp-{os.getpid()}"
    if temp.exists():
        shutil.rmtree(temp)
    shutil.copytree(backup, temp)
    try:
        manifest_path = temp / MANIFEST_NAME
        if not manifest_path.is_file():
            raise ValueError(f"copied backup missing manifest: {manifest_path}")
        verify_manifest(temp, parse_manifest(manifest_path.read_text(encoding="utf-8")))
        if destination.exists():
            shutil.rmtree(destination)
        os.replace(temp, destination)
    except Exception:
        shutil.rmtree(temp, ignore_errors=True)
        raise
    os.utime(destination, None)
    return {
        "destination": str(destination),
        "verified": True,
        "removed_old": prune_offsite(offsite_dir, keep, backup.name, dry_run),
    }


def rclone_sync(
    backup: Path,
    remote: str,
    rclone_bin: str,
    dry_run: bool,
) -> dict[str, Any]:
    target = f"{remote.rstrip('/')}/{backup.name}"
    binary = shutil.which(rclone_bin) or rclone_bin
    if not dry_run and not (Path(binary).is_file() or shutil.which(binary)):
        raise ValueError(f"rclone binary not found: {rclone_bin}")
    if dry_run:
        return {"destination": target, "verified": False, "dry_run": True}
    copy_cmd = [binary, "copy", str(backup), target, "--checksum", "--transfers", "4"]
    copied = subprocess.run(copy_cmd, capture_output=True, text=True)
    if copied.returncode != 0:
        raise ValueError(
            f"rclone copy failed ({copied.returncode}): {copied.stderr.strip() or copied.stdout.strip()}"
        )
    check_cmd = [binary, "check", str(backup), target]
    checked = subprocess.run(check_cmd, capture_output=True, text=True)
    if checked.returncode != 0:
        raise ValueError(
            f"rclone check failed ({checked.returncode}): {checked.stderr.strip() or checked.stdout.strip()}"
        )
    return {"destination": target, "verified": True}


def verify_restore(
    backup: Path,
    home: Path,
    archive_cli: str,
) -> dict[str, Any]:
    cli = Path(archive_cli) if archive_cli else home / "bin" / "tqsdk-archive-cli"
    if not cli.is_file():
        raise ValueError(f"archive cli not found: {cli}")
    config = home / "config" / "archive.toml"
    if not config.is_file():
        raise ValueError(f"archive config not found: {config}")
    with tempfile.TemporaryDirectory(prefix="tqsdk-restore-check-") as tmp:
        target = Path(tmp) / "restore.duckdb"
        command = [
            str(cli),
            "-c",
            str(config),
            "restore",
            str(backup),
            "--db",
            str(target),
            "--force",
        ]
        completed = subprocess.run(command, capture_output=True, text=True)
        if completed.returncode != 0:
            raise ValueError(
                f"restore check failed ({completed.returncode}): "
                f"{completed.stderr.strip() or completed.stdout.strip()}"
            )
        if not target.is_file() or target.stat().st_size == 0:
            raise ValueError(f"restore check did not create {target}")
        size = target.stat().st_size
    return {"verified": True, "restored_bytes": size}


def main() -> int:
    args = parse_args()
    home = Path(args.home).expanduser().resolve()
    dry_run = bool(args.dry_run)
    summary: dict[str, Any] = {
        "ok": True,
        "home": str(home),
        "backup": None,
        "manifest": None,
        "offsite": None,
        "rclone": None,
        "restore": None,
        "dry_run": dry_run,
        "errors": [],
    }
    try:
        backup = resolve_backup(home, args.backup)
        summary["backup"] = str(backup)
        summary["manifest"] = ensure_manifest(backup, args.verify_only, dry_run)
        if args.offsite_dir:
            summary["offsite"] = copy_local_offsite(
                backup,
                Path(args.offsite_dir).expanduser().resolve(),
                args.offsite_keep,
                dry_run,
            )
        if args.rclone_remote:
            summary["rclone"] = rclone_sync(
                backup,
                args.rclone_remote,
                args.rclone_bin,
                dry_run,
            )
        if args.verify_restore:
            if dry_run:
                summary["restore"] = {"verified": False, "dry_run": True}
            else:
                summary["restore"] = verify_restore(backup, home, args.archive_cli)
    except Exception as error:
        summary["ok"] = False
        summary["errors"].append(str(error))
    print(json.dumps(summary, ensure_ascii=False, indent=2))
    return 0 if summary["ok"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
