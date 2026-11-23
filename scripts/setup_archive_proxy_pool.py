#!/usr/bin/env python3
"""Build a local multi-port sing-box config from v2rayN profiles.

This does not modify v2rayN. It only reads its SQLite profile database and the
currently generated sing-box template, then writes a separate config with one
local mixed inbound per selected proxy. The generated file contains proxy
credentials and is written with mode 0600 outside the repository by default.

Example:
  python3 scripts/setup_archive_proxy_pool.py \
      --remarks-regex '专线2.5x-香港0[1-4]' --count 4
"""

from __future__ import annotations

import argparse
import json
import os
import re
import sqlite3
import sys
from pathlib import Path
from typing import Any


def default_v2rayn_root() -> Path:
    return Path.home() / ".local/share/v2rayN"


def parse_args() -> argparse.Namespace:
    root = default_v2rayn_root()
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--v2rayn-root", type=Path, default=root)
    parser.add_argument(
        "--db",
        type=Path,
        default=None,
        help="v2rayN guiNDB.db (default: <v2rayn-root>/guiConfigs/guiNDB.db)",
    )
    parser.add_argument(
        "--template",
        type=Path,
        default=None,
        help="active sing-box config template (default: <v2rayn-root>/binConfigs/config.json)",
    )
    parser.add_argument(
        "--out",
        type=Path,
        default=Path.home() / ".config/tqsdk/archive_proxy_pool.json",
        help="output sing-box config",
    )
    parser.add_argument(
        "--remarks-regex",
        default=r"专线2\.5x-香港0[1-4]",
        help="regex selecting ProfileItem remarks",
    )
    parser.add_argument("--count", type=int, default=4)
    parser.add_argument("--base-port", type=int, default=11001)
    parser.add_argument("--bind", default="127.0.0.1")
    return parser.parse_args()


def load_template(path: Path) -> dict[str, Any]:
    data = json.loads(path.read_text())
    if not isinstance(data, dict):
        raise ValueError(f"template is not a JSON object: {path}")
    outbounds = data.get("outbounds")
    if not isinstance(outbounds, list):
        raise ValueError(f"template has no outbounds: {path}")
    return data


def select_profiles(db_path: Path, pattern: str, count: int) -> list[sqlite3.Row]:
    regex = re.compile(pattern)
    con = sqlite3.connect(f"file:{db_path}?mode=ro", uri=True)
    con.row_factory = sqlite3.Row
    rows = con.execute(
        """
        SELECT Remarks, Address, Port, Password, StreamSecurity, Sni,
               AllowInsecure, ConfigType
        FROM ProfileItem
        WHERE Address IS NOT NULL AND Address <> '' AND Port > 0
        ORDER BY Remarks
        """
    ).fetchall()
    con.close()
    selected = [row for row in rows if regex.search(str(row["Remarks"] or ""))]
    if len(selected) < count:
        raise ValueError(
            f"only {len(selected)} profiles match {pattern!r}; requested {count}"
        )
    return selected[:count]


def build_config(
    template: dict[str, Any],
    profiles: list[sqlite3.Row],
    bind: str,
    base_port: int,
) -> dict[str, Any]:
    outbounds = template.get("outbounds")
    if not isinstance(outbounds, list):
        raise ValueError("template outbounds is not an array")
    proxy_template = next(
        (
            item
            for item in outbounds
            if isinstance(item, dict) and item.get("type") not in {None, "direct", "block"}
        ),
        None,
    )
    if not isinstance(proxy_template, dict):
        raise ValueError("template has no proxy outbound to clone")

    inbounds: list[dict[str, Any]] = []
    generated_outbounds: list[dict[str, Any]] = []
    rules: list[dict[str, Any]] = []
    for index, row in enumerate(profiles):
        name = f"archive-p{index + 1}"
        outbound = json.loads(json.dumps(proxy_template))
        outbound["tag"] = name
        outbound["server"] = str(row["Address"])
        outbound["server_port"] = int(row["Port"])
        if row["Password"] is not None:
            outbound["password"] = str(row["Password"])
        if row["StreamSecurity"] != "tls":
            raise ValueError(f"profile {row['Remarks']!r} is not TLS")
        tls = outbound.setdefault("tls", {})
        if not isinstance(tls, dict):
            raise ValueError(f"profile {row['Remarks']!r} has an invalid TLS template")
        tls["enabled"] = True
        if row["Sni"]:
            tls["server_name"] = str(row["Sni"])
        if row["AllowInsecure"] is not None:
            tls["insecure"] = str(row["AllowInsecure"]).lower() == "true"

        inbounds.append(
            {
                "type": "mixed",
                "tag": f"archive-in-{index + 1}",
                "listen": bind,
                "listen_port": base_port + index,
            }
        )
        rules.append(
            {
                "inbound": [f"archive-in-{index + 1}"],
                "outbound": name,
            }
        )
        generated_outbounds.append(outbound)

    generated_outbounds.append({"type": "direct", "tag": "direct"})
    return {
        "log": {"level": "warn"},
        "inbounds": inbounds,
        "outbounds": generated_outbounds,
        "route": {"rules": rules, "final": "direct"},
    }


def main() -> int:
    args = parse_args()
    args.db = args.db or args.v2rayn_root / "guiConfigs" / "guiNDB.db"
    args.template = args.template or args.v2rayn_root / "binConfigs" / "config.json"
    if args.count <= 0 or args.count > 64:
        print("count must be between 1 and 64", file=sys.stderr)
        return 2
    if not args.db.is_file() or not args.template.is_file():
        print(f"missing v2rayN files: db={args.db} template={args.template}", file=sys.stderr)
        return 2

    profiles = select_profiles(args.db, args.remarks_regex, args.count)
    config = build_config(load_template(args.template), profiles, args.bind, args.base_port)

    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(config, ensure_ascii=False, indent=2) + "\n")
    os.chmod(args.out, 0o600)

    print(f"wrote proxy pool config: {args.out} mode=0600")
    for index, row in enumerate(profiles):
        print(f"  p{index + 1}: {row['Remarks']} -> {args.bind}:{args.base_port + index}")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except (OSError, ValueError, sqlite3.Error, json.JSONDecodeError) as exc:
        print(f"setup_archive_proxy_pool failed: {exc}", file=sys.stderr)
        raise SystemExit(1)
