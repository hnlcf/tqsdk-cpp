#!/usr/bin/env python3
"""Inspect TLS certificate expiry for the deployed TQSDK configuration.

Discovers PEM certificates referenced by config/*.toml (keys ending in
`_file` or `file` pointing to PEM/CRT files) and scans config/tls/*.pem|crt.
Outputs a JSON report with per-certificate days remaining and expiring/expired
lists. Exit code is always 0 unless configuration cannot be read; callers such
as the infra monitor interpret the JSON.
"""

from __future__ import annotations

import argparse
import json
import ssl
import subprocess
import sys
import time
import tomllib
from pathlib import Path
from typing import Any


def collect_tls_paths(config_root: Path) -> list[Path]:
    found: set[Path] = set()
    if config_root.is_dir():
        for path in sorted(config_root.glob("tls/*.pem")) + sorted(
            config_root.glob("tls/*.crt")
        ):
            if path.is_file():
                found.add(path.resolve())
        for toml_path in sorted(config_root.glob("*.toml")):
            try:
                data = tomllib.loads(toml_path.read_text(encoding="utf-8"))
            except (OSError, tomllib.TOMLDecodeError):
                continue
            walk(data, config_root.parent, found)
    return sorted(found)


def walk(value: Any, base: Path, out: set[Path]) -> None:
    if isinstance(value, dict):
        for key, item in value.items():
            if isinstance(item, str) and (
                key.endswith("_file") or key in ("file", "cert_file", "ca_file")
            ):
                lower = item.lower()
                if lower.endswith((".pem", ".crt")):
                    candidate = Path(item)
                    if not candidate.is_absolute():
                        candidate = base / candidate
                    if candidate.is_file():
                        out.add(candidate.resolve())
            else:
                walk(item, base, out)
    elif isinstance(value, list):
        for item in value:
            walk(item, base, out)


def inspect_cert(path: Path) -> dict[str, Any]:
    proc = subprocess.run(
        [
            "openssl",
            "x509",
            "-in",
            str(path),
            "-noout",
            "-subject",
            "-enddate",
        ],
        capture_output=True,
        text=True,
        check=False,
    )
    if proc.returncode != 0:
        return {
            "path": str(path),
            "subject": "",
            "not_after": "",
            "expires_epoch": 0.0,
            "days_remaining": 0.0,
            "status": "error",
            "error": proc.stderr.strip() or "openssl x509 failed",
        }
    subject = ""
    not_after = ""
    for line in proc.stdout.splitlines():
        if line.startswith("subject="):
            subject = line.split("=", 1)[1].strip()
        elif line.startswith("notAfter="):
            not_after = line.split("=", 1)[1].strip()
    try:
        expires = float(ssl.cert_time_to_seconds(not_after))
    except (ValueError, OverflowError):
        expires = 0.0
    days = (expires - time.time()) / 86400.0 if expires else 0.0
    return {
        "path": str(path),
        "subject": subject,
        "not_after": not_after,
        "expires_epoch": expires,
        "days_remaining": round(days, 2),
        "status": "ok",
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--home",
        default="/home/hnlcf/Applications/tqsdk",
    )
    parser.add_argument("--warn-days", type=float, default=30.0)
    args = parser.parse_args()

    home = Path(args.home)
    configs = collect_tls_paths(home / "config")
    if not configs:
        print(
            json.dumps(
                {
                    "ok": True,
                    "warn_days": args.warn_days,
                    "certs": [],
                    "expiring": [],
                    "expired": [],
                },
                ensure_ascii=False,
            )
        )
        return 0
    certs: list[dict[str, Any]] = []
    for path in configs:
        cert = inspect_cert(path)
        if cert.get("status") == "error":
            certs.append(cert)
            continue
        days = float(cert["days_remaining"])
        if days <= 0:
            cert["status"] = "expired"
        elif days <= args.warn_days:
            cert["status"] = "warning"
        certs.append(cert)
    expiring = [cert for cert in certs if cert.get("status") in ("warning", "expired")]
    expired = [cert for cert in certs if cert.get("status") == "expired"]
    errors = [cert for cert in certs if cert.get("status") == "error"]
    print(
        json.dumps(
            {
                "ok": not expiring and not errors,
                "warn_days": args.warn_days,
                "certs": certs,
                "expiring": expiring,
                "expired": expired,
                "errors": errors,
            },
            ensure_ascii=False,
        )
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
