#!/usr/bin/env python3
"""Prune old logs/test artifacts, archive ticks and backups for a TQSDK deployment.

The script is intentionally conservative: it only removes files matching known
TQSDK-generated patterns and never touches active config/state files, and it
supports --dry-run. Backup pruning always preserves the most recent
--backup-keep directories even when they are older than --backup-days. Tick
partitions under archive/ticks are pruned by age while empty hive directories
are removed. Disk usage is reported and an optional safety floor can fail the
run before disk exhaustion.
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
import time
from pathlib import Path
from typing import Any


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--home",
        default=os.environ.get("TQSDK_HOME", "/home/hnlcf/Applications/tqsdk"),
    )
    parser.add_argument("--dry-run", action="store_true")
    parser.add_argument("--logs-days", type=float, default=30.0)
    parser.add_argument("--smoke-days", type=float, default=30.0)
    parser.add_argument("--alerts-days", type=float, default=90.0)
    parser.add_argument("--backup-days", type=float, default=30.0)
    parser.add_argument("--backup-keep", type=int, default=7)
    parser.add_argument("--tick-days", type=float, default=180.0)
    parser.add_argument(
        "--tick-max-gb",
        type=float,
        default=20.0,
        help="Maximum total parquet tick bytes to retain; 0 disables capacity pruning.",
    )
    parser.add_argument("--min-free-gb", type=float, default=5.0)
    parser.add_argument("--agent-dynamic-days", type=float, default=7.0)
    parser.add_argument("--alerts-max-bytes", type=int, default=10 * 1024 * 1024)
    return parser.parse_args()


def remove_file(path: Path, cutoff: float, dry_run: bool, summary: dict[str, Any]) -> bool:
    try:
        mtime = path.stat().st_mtime
    except OSError:
        return False
    if mtime >= cutoff:
        return False
    summary["removed_files"].append(str(path))
    if not dry_run:
        try:
            path.unlink()
        except OSError as error:
            summary["errors"].append(f"remove {path}: {error}")
            return False
    return True


def prune_patterns(
    base: Path,
    patterns: list[str],
    max_age_days: float,
    now: float,
    dry_run: bool,
    summary: dict[str, Any],
) -> None:
    if not base.is_dir():
        return
    cutoff = now - max_age_days * 86400.0
    for pattern in patterns:
        for path in sorted(base.glob(pattern)):
            if path.is_file() or path.is_symlink():
                remove_file(path, cutoff, dry_run, summary)


def prune_backups(
    home: Path,
    backup_days: float,
    backup_keep: int,
    now: float,
    dry_run: bool,
    summary: dict[str, Any],
) -> None:
    base = home / "archive" / "backups"
    if not base.is_dir():
        return
    entries: list[tuple[Path, float]] = []
    for path in base.iterdir():
        if path.is_dir() and not path.is_symlink() and path.name.startswith("backup_"):
            try:
                entries.append((path, path.stat().st_mtime))
            except OSError:
                continue
    entries.sort(key=lambda item: (item[1], item[0].name), reverse=True)
    cutoff = now - backup_days * 86400.0
    keep = max(0, backup_keep)
    for index, (path, mtime) in enumerate(entries):
        if index < keep:
            continue
        if mtime >= cutoff:
            continue
        summary["removed_backups"].append(str(path))
        if not dry_run:
            try:
                shutil.rmtree(path)
            except OSError as error:
                summary["errors"].append(f"remove backup {path}: {error}")


def cleanup_empty_tick_dirs(base: Path) -> None:
    for dirpath, _dirnames, _filenames in os.walk(base, topdown=False):
        directory = Path(dirpath)
        if directory == base:
            continue
        try:
            if not any(directory.iterdir()):
                directory.rmdir()
        except OSError:
            pass


def prune_ticks(
    home: Path,
    tick_days: float,
    now: float,
    dry_run: bool,
    summary: dict[str, Any],
) -> set[str]:
    base = home / "archive" / "ticks"
    removed_paths: set[str] = set()
    if not base.is_dir():
        return removed_paths
    cutoff = now - tick_days * 86400.0
    removed = 0
    reclaimed = 0
    for path in sorted(base.rglob("*.parquet")):
        if path.is_symlink() or not path.is_file():
            continue
        try:
            stat = path.stat()
        except OSError:
            continue
        if stat.st_mtime >= cutoff:
            continue
        if not dry_run:
            try:
                path.unlink()
            except OSError as error:
                summary["errors"].append(f"remove tick {path}: {error}")
                continue
        removed_paths.add(str(path))
        removed += 1
        reclaimed += stat.st_size
    if not dry_run:
        cleanup_empty_tick_dirs(base)
    summary["removed_tick_files"] = removed
    summary["reclaimed_tick_bytes"] = reclaimed
    return removed_paths


def enforce_tick_capacity(
    home: Path,
    tick_max_gb: float,
    excluded: set[str],
    dry_run: bool,
    summary: dict[str, Any],
) -> None:
    """Bound total tick parquet storage by removing the oldest files.

    The newest file is always kept so an actively written partition is not
    deleted by capacity cleanup; age retention remains the final backstop.
    """
    limit = int(max(0.0, tick_max_gb) * 1024**3)
    if limit <= 0:
        return
    base = home / "archive" / "ticks"
    if not base.is_dir():
        return
    entries: list[tuple[float, str, Path, int]] = []
    for path in sorted(base.rglob("*.parquet")):
        if path.is_symlink() or not path.is_file() or str(path) in excluded:
            continue
        try:
            stat = path.stat()
        except OSError:
            continue
        entries.append((stat.st_mtime, str(path), path, stat.st_size))
    total = sum(item[3] for item in entries)
    if total <= limit or len(entries) <= 1:
        return
    entries.sort(key=lambda item: (item[0], item[1]))
    removed = 0
    reclaimed = 0
    for _mtime, path_text, path, size in entries[:-1]:
        if total <= limit:
            break
        if not dry_run:
            try:
                path.unlink()
            except OSError as error:
                summary["errors"].append(f"remove tick capacity {path}: {error}")
                continue
        total -= size
        removed += 1
        reclaimed += size
    if not dry_run:
        cleanup_empty_tick_dirs(base)
    summary["removed_tick_capacity_files"] = removed
    summary["reclaimed_tick_capacity_bytes"] = reclaimed


def report_disk(
    home: Path,
    min_free_gb: float,
    summary: dict[str, Any],
) -> None:
    probe = home if home.exists() else home.parent
    usage = shutil.disk_usage(probe)
    used_percent = round(usage.used / usage.total * 100.0, 2) if usage.total else 0.0
    summary["disk"] = {
        "path": str(probe),
        "total_bytes": usage.total,
        "used_bytes": usage.used,
        "free_bytes": usage.free,
        "used_percent": used_percent,
    }
    minimum = int(min_free_gb * 1024**3)
    if min_free_gb > 0 and usage.free < minimum:
        summary["errors"].append(
            f"disk free {usage.free} bytes below --min-free-gb {min_free_gb:g}"
        )


def rotate_alerts(
    home: Path,
    alerts_days: float,
    max_bytes: int,
    now: float,
    dry_run: bool,
    summary: dict[str, Any],
) -> None:
    logs = home / "logs"
    alerts = logs / "alerts.jsonl"
    archive_dir = logs / "archive"
    if alerts.is_file():
        stat = alerts.stat()
        old = stat.st_mtime < now - alerts_days * 86400.0
        large = stat.st_size >= max_bytes
        if old or large:
            stamp = time.strftime("%Y%m%d_%H%M%S", time.localtime(now))
            target = archive_dir / f"alerts-{stamp}.jsonl"
            summary["rotated_alerts"] = str(target)
            if not dry_run:
                try:
                    archive_dir.mkdir(parents=True, exist_ok=True)
                    os.chmod(archive_dir, 0o700)
                    shutil.move(str(alerts), str(target))
                    os.chmod(target, 0o600)
                except OSError as error:
                    summary["errors"].append(f"rotate alerts: {error}")
    if archive_dir.is_dir():
        cutoff = now - alerts_days * 86400.0
        for path in sorted(archive_dir.glob("alerts-*.jsonl")):
            remove_file(path, cutoff, dry_run, summary)


def main() -> int:
    args = parse_args()
    home = Path(args.home).expanduser().resolve()
    now = time.time()
    dry_run = bool(args.dry_run)
    summary: dict[str, Any] = {
        "ok": True,
        "home": str(home),
        "dry_run": dry_run,
        "removed_files": [],
        "removed_backups": [],
        "removed_tick_files": 0,
        "reclaimed_tick_bytes": 0,
        "removed_tick_capacity_files": 0,
        "reclaimed_tick_capacity_bytes": 0,
        "rotated_alerts": None,
        "disk": None,
        "errors": [],
    }

    logs = home / "logs"
    prune_patterns(
        logs / "live_soak",
        ["ctp_session_*.jsonl"],
        args.logs_days,
        now,
        dry_run,
        summary,
    )
    prune_patterns(logs / "live_reconcile", ["*.json"], args.logs_days, now, dry_run, summary)
    prune_patterns(
        logs / "live_infra",
        ["infra_*.jsonl"],
        args.logs_days,
        now,
        dry_run,
        summary,
    )
    prune_patterns(
        logs / "live_acceptance",
        ["simnow_acceptance_*.*"],
        args.logs_days,
        now,
        dry_run,
        summary,
    )
    prune_patterns(
        logs / "manager_local_smoke",
        ["manager_local_smoke_*.*"],
        args.smoke_days,
        now,
        dry_run,
        summary,
    )
    prune_patterns(logs, ["full-chain-*.json", "full-chain-*.log"], args.logs_days, now, dry_run, summary)
    prune_patterns(
        home / "run" / "agent" / "logs",
        ["sim-dynamic-*.log*"],
        args.agent_dynamic_days,
        now,
        dry_run,
        summary,
    )
    rotate_alerts(
        home,
        args.alerts_days,
        max(1, args.alerts_max_bytes),
        now,
        dry_run,
        summary,
    )
    prune_backups(
        home,
        args.backup_days,
        args.backup_keep,
        now,
        dry_run,
        summary,
    )
    removed_ticks = prune_ticks(home, args.tick_days, now, dry_run, summary)
    enforce_tick_capacity(home, args.tick_max_gb, removed_ticks, dry_run, summary)
    report_disk(home, args.min_free_gb, summary)
    summary["ok"] = not summary["errors"]
    print(json.dumps(summary, ensure_ascii=False, indent=2))
    return 0 if summary["ok"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
