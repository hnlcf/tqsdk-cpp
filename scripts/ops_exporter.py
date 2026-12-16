#!/usr/bin/env python3
"""Prometheus text exporter for TQSDK operational disk/backup/cert metrics.

Serves `/metrics` on loopback so Prometheus can scrape deployment health that
is not exposed by node/archive process metrics: filesystem free space, archive
DB/tick footprint, local and offsite backup freshness/checksum manifests, and
local TLS leaf certificate expiry.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import signal
import subprocess
import threading
import time
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any

BACKUP_RE = re.compile(r"^backup_(\d{10,})$")
TICK_SCAN_INTERVAL = 30.0


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--home",
        default=os.environ.get("TQSDK_HOME", "/home/hnlcf/Applications/tqsdk"),
    )
    parser.add_argument("--bind", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=9095)
    return parser.parse_args()


def iso_now() -> str:
    return datetime.now().astimezone().isoformat(timespec="seconds")


def dir_size(path: Path) -> int:
    total = 0
    if not path.is_dir():
        return 0
    for root, _dirs, files in os.walk(path):
        for name in files:
            try:
                total += os.path.getsize(os.path.join(root, name))
            except OSError:
                pass
    return total


def read_env_file(path: Path) -> dict[str, str]:
    values: dict[str, str] = {}
    if not path.is_file():
        return values
    try:
        lines = path.read_text(encoding="utf-8").splitlines()
    except OSError:
        return values
    for line in lines:
        line = line.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        key, value = line.split("=", 1)
        values[key.strip()] = value.strip().strip("\"'")
    return values


def backup_timestamp(path: Path) -> float:
    match = BACKUP_RE.match(path.name)
    try:
        if match:
            value = int(match.group(1))
            return value / 1000.0 if value >= 10**12 else float(value)
    except ValueError:
        pass
    try:
        return path.stat().st_mtime
    except OSError:
        return 0.0


def latest_backup_dir(base: Path) -> Path | None:
    if not base.is_dir():
        return None
    candidates: list[tuple[float, str, Path]] = []
    for entry in base.iterdir():
        if entry.is_dir() and not entry.is_symlink() and BACKUP_RE.match(entry.name):
            candidates.append((backup_timestamp(entry), entry.name, entry))
    if not candidates:
        return None
    candidates.sort(key=lambda item: (item[0], item[1]), reverse=True)
    return candidates[0][2]


def backup_stats(base: Path) -> dict[str, Any]:
    count = 0
    if base.is_dir():
        count = sum(
            1
            for entry in base.iterdir()
            if entry.is_dir() and not entry.is_symlink() and BACKUP_RE.match(entry.name)
        )
    latest = latest_backup_dir(base)
    if latest is None:
        return {"count": count, "timestamp": 0.0, "bytes": 0, "manifest": 0}
    manifest = latest / "SHA256SUMS"
    manifest_ok = 0
    if manifest.is_file():
        try:
            lines = [
                line
                for line in manifest.read_text(encoding="utf-8").splitlines()
                if line.strip()
            ]
            manifest_ok = 1 if lines else 0
            for line in lines:
                parts = line.split("  ", 1)
                if len(parts) != 2 or len(parts[0]) != 64:
                    manifest_ok = 0
                    break
        except OSError:
            manifest_ok = 0
    return {
        "count": count,
        "timestamp": backup_timestamp(latest),
        "bytes": dir_size(latest),
        "manifest": manifest_ok,
    }


def certificate_expiries(tls_dir: Path, cache: dict[str, tuple[float, float]]) -> dict[str, float]:
    result: dict[str, float] = {}
    if not tls_dir.is_dir():
        return result
    for cert in sorted(tls_dir.glob("*.pem")):
        try:
            stat = cert.stat()
        except OSError:
            continue
        key = str(cert)
        cached = cache.get(key)
        if cached and cached[0] == stat.st_mtime:
            result[cert.name] = cached[1]
            continue
        try:
            completed = subprocess.run(
                ["openssl", "x509", "-in", str(cert), "-noout", "-enddate"],
                capture_output=True,
                text=True,
                timeout=5,
            )
            if completed.returncode != 0:
                continue
            raw = completed.stdout.strip().split("=", 1)[-1]
            expiry = (
                datetime.strptime(raw, "%b %d %H:%M:%S %Y %Z")
                .replace(tzinfo=timezone.utc)
                .timestamp()
            )
        except Exception:
            continue
        cache[key] = (stat.st_mtime, expiry)
        result[cert.name] = expiry
    return result


def listening_tcp_ports() -> set[int]:
    ports: set[int] = set()
    for name in ("/proc/net/tcp", "/proc/net/tcp6"):
        try:
            lines = Path(name).read_text(encoding="ascii").splitlines()[1:]
        except OSError:
            continue
        for line in lines:
            fields = line.split()
            if len(fields) < 4 or fields[3].upper() != "0A":
                continue
            try:
                port = int(fields[1].rsplit(":", 1)[1], 16)
            except (IndexError, ValueError):
                continue
            ports.add(port)
    return ports


def proxy_pool_stats(home: Path) -> dict[str, Any] | None:
    path = home / "config" / "singbox-pool.json"
    if not path.is_file():
        return None
    try:
        config = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None
    if not isinstance(config, dict):
        return None
    outbounds = config.get("outbounds")
    nodes = (
        sum(
            1
            for item in outbounds
            if isinstance(item, dict) and item.get("type") == "anytls"
        )
        if isinstance(outbounds, list)
        else 0
    )
    inbounds = config.get("inbounds")
    expected_ports: set[int] = set()
    inbound_count = 0
    if isinstance(inbounds, list):
        for item in inbounds:
            if not isinstance(item, dict):
                continue
            inbound_count += 1
            port = item.get("listen_port")
            if isinstance(port, int) and port > 0:
                expected_ports.add(port)
    listening = listening_tcp_ports()
    return {
        "nodes": nodes,
        "inbounds": inbound_count,
        "expected_ports": len(expected_ports),
        "listening_ports": len(expected_ports & listening),
        "missing_ports": len(expected_ports - listening),
    }


class Collector:
    def __init__(self, home: Path):
        self.home = home
        self.tls_cache: dict[str, tuple[float, float]] = {}
        self.tick_cache_time = 0.0
        self.tick_cache: tuple[int, int] = (0, 0)

    def family(self, name: str, help_text: str, samples: list[tuple[str, float]]) -> list[str]:
        if not samples:
            return []
        lines = [f"# HELP {name} {help_text}", f"# TYPE {name} gauge"]
        for labels, value in samples:
            suffix = f"{{{labels}}}" if labels else ""
            if isinstance(value, int):
                rendered = str(value)
            elif isinstance(value, float) and value.is_integer():
                rendered = str(int(value))
            elif abs(value) >= 1_000_000:
                rendered = f"{value:.3f}".rstrip("0").rstrip(".")
            else:
                rendered = f"{value:.6g}"
            lines.append(f"{name}{suffix} {rendered}")
        return lines

    def metrics_text(self) -> str:
        now = time.time()
        lines = [
            "# HELP tqsdk_ops_exporter_up Ops exporter availability",
            "# TYPE tqsdk_ops_exporter_up gauge",
            "tqsdk_ops_exporter_up 1",
            "# HELP tqsdk_ops_collected_timestamp_seconds Exporter collection timestamp",
            "# TYPE tqsdk_ops_collected_timestamp_seconds gauge",
            f"tqsdk_ops_collected_timestamp_seconds {now:.3f}",
        ]
        probe = self.home if self.home.exists() else self.home.parent
        try:
            usage = shutil.disk_usage(probe)
            label = f'path="{probe}"'
            lines += self.family(
                "tqsdk_ops_disk_total_bytes", "Filesystem total bytes", [(label, usage.total)]
            )
            lines += self.family(
                "tqsdk_ops_disk_free_bytes", "Filesystem free bytes", [(label, usage.free)]
            )
            used_percent = (usage.used / usage.total * 100.0) if usage.total else 0.0
            lines += self.family(
                "tqsdk_ops_disk_used_percent",
                "Filesystem used percent",
                [(label, round(used_percent, 3))],
            )
        except OSError:
            pass

        archive_db = self.home / "archive" / "archive.duckdb"
        try:
            db_bytes = archive_db.stat().st_size if archive_db.is_file() else 0
        except OSError:
            db_bytes = 0
        lines += self.family(
            "tqsdk_ops_archive_db_bytes", "Archive DuckDB file size in bytes", [("", db_bytes)]
        )

        if now - self.tick_cache_time >= TICK_SCAN_INTERVAL:
            ticks_dir = self.home / "archive" / "ticks"
            tick_files = 0
            tick_bytes = 0
            if ticks_dir.is_dir():
                for root, _dirs, files in os.walk(ticks_dir):
                    for name in files:
                        if not name.endswith(".parquet"):
                            continue
                        try:
                            tick_bytes += os.path.getsize(os.path.join(root, name))
                            tick_files += 1
                        except OSError:
                            pass
            self.tick_cache = (tick_files, tick_bytes)
            self.tick_cache_time = now
        lines += self.family(
            "tqsdk_ops_archive_ticks_files", "Archive tick parquet file count", [("", self.tick_cache[0])]
        )
        lines += self.family(
            "tqsdk_ops_archive_ticks_bytes", "Archive tick parquet total bytes", [("", self.tick_cache[1])]
        )

        backups = backup_stats(self.home / "archive" / "backups")
        lines += self.family(
            "tqsdk_ops_backup_count", "Archive backup directory count", [("", backups["count"])]
        )
        lines += self.family(
            "tqsdk_ops_backup_latest_timestamp_seconds",
            "Latest archive backup timestamp (Unix seconds)",
            [("", backups["timestamp"])],
        )
        lines += self.family(
            "tqsdk_ops_backup_latest_bytes",
            "Latest archive backup total bytes",
            [("", backups["bytes"])],
        )
        lines += self.family(
            "tqsdk_ops_backup_manifest_present",
            "Latest archive backup has a valid SHA256SUMS manifest",
            [("", backups["manifest"])],
        )
        if backups["timestamp"] > 0:
            lines += self.family(
                "tqsdk_ops_backup_age_seconds",
                "Age of latest archive backup in seconds",
                [("", max(0.0, now - backups["timestamp"]))],
            )
            lines += self.family(
                "tqsdk_ops_backup_latest_age_seconds",
                "Alias of tqsdk_ops_backup_age_seconds",
                [("", max(0.0, now - backups["timestamp"]))],
            )

        env = read_env_file(self.home / "config" / "backup.env")
        offsite_dir = env.get("TQSDK_BACKUP_OFFSITE_DIR", "").strip()
        if offsite_dir:
            offsite = backup_stats(Path(offsite_dir).expanduser())
            lines += self.family(
                "tqsdk_ops_offsite_backup_count",
                "Offsite backup directory count",
                [("", offsite["count"])],
            )
            lines += self.family(
                "tqsdk_ops_offsite_backup_manifest_present",
                "Latest offsite backup has a valid SHA256SUMS manifest",
                [("", offsite["manifest"])],
            )
            if offsite["timestamp"] > 0:
                lines += self.family(
                    "tqsdk_ops_offsite_backup_latest_timestamp_seconds",
                    "Latest offsite backup timestamp (Unix seconds)",
                    [("", offsite["timestamp"])],
                )
                lines += self.family(
                    "tqsdk_ops_offsite_backup_age_seconds",
                    "Age of latest offsite backup in seconds",
                    [("", max(0.0, now - offsite["timestamp"]))],
                )
                lines += self.family(
                    "tqsdk_ops_offsite_backup_latest_age_seconds",
                    "Alias of tqsdk_ops_offsite_backup_age_seconds",
                    [("", max(0.0, now - offsite["timestamp"]))],
                )

        compact_result = self.home / "logs" / "archive_compact" / "last-run.json"
        if compact_result.is_file():
            try:
                compact_stat = compact_result.stat()
                compact_data = json.loads(compact_result.read_text(encoding="utf-8"))
                lines += self.family(
                    "tqsdk_ops_archive_compact_ok",
                    "Latest scheduled archive tick compaction succeeded",
                    [("", 1 if compact_data.get("ok") else 0)],
                )
                lines += self.family(
                    "tqsdk_ops_archive_compact_age_seconds",
                    "Age of latest archive tick compaction result",
                    [("", max(0.0, now - compact_stat.st_mtime))],
                )
            except (OSError, ValueError):
                pass

        update_result = self.home / "logs" / "archive_update" / "last-run.json"
        if update_result.is_file():
            try:
                update_stat = update_result.stat()
                update_data = json.loads(update_result.read_text(encoding="utf-8"))
                lines += self.family(
                    "tqsdk_ops_archive_update_ok",
                    "Latest scheduled archive incremental update and derive succeeded",
                    [("", 1 if update_data.get("ok") else 0)],
                )
                lines += self.family(
                    "tqsdk_ops_archive_update_age_seconds",
                    "Age of latest scheduled archive update result",
                    [("", max(0.0, now - update_stat.st_mtime))],
                )
            except (OSError, ValueError):
                pass

        pool = proxy_pool_stats(self.home)
        if pool is not None:
            lines += self.family(
                "tqsdk_ops_proxy_pool_nodes",
                "Anytls node outbounds in the local sing-box proxy pool",
                [("", pool["nodes"])],
            )
            lines += self.family(
                "tqsdk_ops_proxy_pool_inbounds",
                "Mixed inbounds configured in the local sing-box proxy pool",
                [("", pool["inbounds"])],
            )
            lines += self.family(
                "tqsdk_ops_proxy_pool_expected_ports",
                "Expected local listening ports for the sing-box proxy pool",
                [("", pool["expected_ports"])],
            )
            lines += self.family(
                "tqsdk_ops_proxy_pool_listening_ports",
                "Proxy pool local ports currently in LISTEN state",
                [("", pool["listening_ports"])],
            )

        certs = certificate_expiries(self.home / "config" / "tls", self.tls_cache)
        lines += self.family(
            "tqsdk_ops_certificate_count", "Local TLS PEM certificate count", [("", len(certs))]
        )
        if certs:
            cert_samples = [
                (f'name="{name}"', expiry) for name, expiry in sorted(certs.items())
            ]
            lines += self.family(
                "tqsdk_ops_certificate_expiry_timestamp_seconds",
                "TLS certificate expiry timestamp (Unix seconds)",
                cert_samples,
            )
            lines += self.family(
                "tqsdk_ops_certificate_min_expiry_seconds",
                "Seconds until earliest TLS certificate expiry",
                [("", min(certs.values()) - now)],
            )
        return "\n".join(lines) + "\n"


def make_handler(collector: Collector):
    class Handler(BaseHTTPRequestHandler):
        server_version = "tqsdk-ops-exporter/1"

        def log_message(self, format: str, *args: Any) -> None:
            print(
                json.dumps(
                    {"ts": iso_now(), "source": "ops_exporter", "message": format % args},
                    ensure_ascii=False,
                ),
                flush=True,
            )

        def send_text(self, status: int, content_type: str, body: str) -> None:
            encoded = body.encode("utf-8")
            self.send_response(status)
            self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(len(encoded)))
            self.end_headers()
            self.wfile.write(encoded)

        def do_GET(self) -> None:  # noqa: N802 - BaseHTTPRequestHandler API
            path = self.path.split("?", 1)[0]
            if path == "/healthz":
                self.send_text(
                    200,
                    "application/json",
                    json.dumps({"ok": True, "service": "tqsdk-ops-exporter"}),
                )
                return
            if path == "/metrics":
                try:
                    body = collector.metrics_text()
                except Exception as error:
                    self.send_text(
                        500,
                        "text/plain; version=0.0.4",
                        f"# collector error: {error}\n",
                    )
                    return
                self.send_text(200, "text/plain; version=0.0.4; charset=utf-8", body)
                return
            self.send_text(404, "application/json", json.dumps({"ok": False, "error": "not found"}))

    return Handler


def main() -> int:
    args = parse_args()
    home = Path(args.home).expanduser().resolve()
    collector = Collector(home)
    server = ThreadingHTTPServer((args.bind, args.port), make_handler(collector))
    server.daemon_threads = True

    def stop(_signum: int, _frame: Any) -> None:
        threading.Thread(target=server.shutdown, daemon=True).start()

    signal.signal(signal.SIGTERM, stop)
    signal.signal(signal.SIGINT, stop)
    print(
        json.dumps(
            {
                "ts": iso_now(),
                "service": "tqsdk-ops-exporter",
                "bind": f"{args.bind}:{args.port}",
                "home": str(home),
            },
            ensure_ascii=False,
        ),
        flush=True,
    )
    try:
        server.serve_forever(poll_interval=0.5)
    finally:
        server.server_close()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
