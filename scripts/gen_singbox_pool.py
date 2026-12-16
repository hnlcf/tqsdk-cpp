#!/usr/bin/env python3
"""Generate a sing-box anytls proxy pool from the V2RayN profile database.

The output contains credentials and must be kept private (mode 0600).  It is
intended for a local-only mixed inbound that archive backfills can point at.
"""

from __future__ import annotations

import argparse
import json
import os
import sqlite3
import sys
from pathlib import Path

DEFAULT_DB = Path.home() / ".local/share/v2rayN/guiConfigs/guiNDB.db"


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser()
    parser.add_argument("--db", type=Path, default=DEFAULT_DB)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--listen", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=10810)
    parser.add_argument(
        "--inbound-base",
        type=int,
        default=10901,
        help="first local port for per-node mixed inbounds (default 10901)",
    )
    parser.add_argument(
        "--balanced-groups",
        type=int,
        default=8,
        help=(
            "number of sharded urltest mixed inbounds for automatic node failover "
            "(default 8; 0 disables)"
        ),
    )
    parser.add_argument(
        "--balanced-inbound-base",
        type=int,
        default=10820,
        help="first local port for balanced urltest mixed inbounds (default 10820)",
    )
    parser.add_argument(
        "--urltest-url",
        default="https://openmd.shinnytech.com/",
        help=(
            "urltest probe URL for automatic outbounds "
            "(default https://openmd.shinnytech.com/)"
        ),
    )
    parser.add_argument(
        "--urltest-interval",
        default="1m",
        help="urltest health-check interval for automatic outbounds (default 1m)",
    )
    parser.add_argument(
        "--node-failover",
        action="store_true",
        help=(
            "route per-node mixed inbounds through the sharded urltest groups "
            "instead of pinning each port to one fixed node"
        ),
    )
    parser.add_argument(
        "--allow-empty",
        action="store_true",
        help="write a config even when no anytls profiles are found",
    )
    return parser.parse_args()


def bool_value(value: object) -> bool:
    if isinstance(value, bool):
        return value
    return str(value or "").strip().lower() in {"1", "true", "yes", "on"}


def tls_for(row: sqlite3.Row) -> dict[str, object]:
    server_name = (row["Sni"] or "").strip() or row["Address"]
    tls: dict[str, object] = {
        "enabled": True,
        "server_name": server_name,
        "insecure": bool_value(row["AllowInsecure"]),
    }
    alpn = [item.strip() for item in (row["Alpn"] or "").split(",") if item.strip()]
    if alpn:
        tls["alpn"] = alpn
    fingerprint = (row["Fingerprint"] or "").strip()
    if fingerprint:
        tls["utls"] = {"enabled": True, "fingerprint": fingerprint}
    return tls


def main() -> int:
    args = parse_args()
    if not args.db.is_file():
        print(f"V2RayN database not found: {args.db}", file=sys.stderr)
        return 1

    connection = sqlite3.connect(f"file:{args.db}?mode=ro", uri=True)
    connection.row_factory = sqlite3.Row
    rows = connection.execute(
        """
        SELECT Address, Port, Password, Sni, AllowInsecure, Alpn, Fingerprint
        FROM ProfileItem
        WHERE ConfigType = 11 AND CoreType = 24
          AND Address <> '' AND Port > 0 AND Password <> ''
        ORDER BY Address, Port
        """
    ).fetchall()
    connection.close()

    if not rows:
        print("no usable anytls profiles found", file=sys.stderr)
        if not args.allow_empty:
            return 1

    nodes: list[dict[str, object]] = []
    tags: list[str] = []
    inbounds: list[dict[str, object]] = [
        {
            "type": "mixed",
            "tag": "mixed-in",
            "listen": args.listen,
            "listen_port": args.port,
        }
    ]
    route_rules: list[dict[str, object]] = []
    node_urls: list[str] = []
    balanced_urls: list[str] = []
    for index, row in enumerate(rows, start=1):
        tag = f"node-{index:02d}"
        tags.append(tag)
        nodes.append(
            {
                "type": "anytls",
                "tag": tag,
                "server": row["Address"],
                "server_port": int(row["Port"]),
                "password": row["Password"],
                "tls": tls_for(row),
            }
        )
        inbound_tag = f"in-{index:02d}"
        inbound_port = args.inbound_base + index - 1
        inbounds.append(
            {
                "type": "mixed",
                "tag": inbound_tag,
                "listen": args.listen,
                "listen_port": inbound_port,
            }
        )
        route_rules.append({"inbound": [inbound_tag], "outbound": tag})
        node_urls.append(f"http://{args.listen}:{inbound_port}")

    balanced_groups = max(0, args.balanced_groups)
    shard_groups: list[tuple[str, list[str]]] = []
    if tags and balanced_groups:
        group_count = min(balanced_groups, len(tags))
        shard_members: list[list[str]] = [[] for _ in range(group_count)]
        for index, tag in enumerate(tags):
            shard_members[index % group_count].append(tag)
        for index, members in enumerate(shard_members, start=1):
            group_tag = f"auto-{index:02d}"
            inbound_tag = f"in-balanced-{index:02d}"
            inbound_port = args.balanced_inbound_base + index - 1
            shard_groups.append((group_tag, members))
            inbounds.append(
                {
                    "type": "mixed",
                    "tag": inbound_tag,
                    "listen": args.listen,
                    "listen_port": inbound_port,
                }
            )
            route_rules.append({"inbound": [inbound_tag], "outbound": group_tag})
            balanced_urls.append(f"http://{args.listen}:{inbound_port}")
    if args.node_failover and shard_groups:
        for index in range(len(tags)):
            route_rules[index]["outbound"] = shard_groups[index % len(shard_groups)][0]

    outbounds: list[dict[str, object]] = []
    if tags:
        outbounds.append(
            {
                "type": "urltest",
                "tag": "auto",
                "outbounds": tags,
                "url": args.urltest_url,
                "interval": args.urltest_interval,
                "tolerance": 50,
            }
        )
        outbounds.append(
            {
                "type": "selector",
                "tag": "pool",
                "outbounds": ["auto", *tags],
                "default": "auto",
            }
        )
        for group_tag, members in shard_groups:
            outbounds.append(
                {
                    "type": "urltest",
                    "tag": group_tag,
                    "outbounds": members,
                    "url": args.urltest_url,
                    "interval": args.urltest_interval,
                    "tolerance": 50,
                }
            )
        outbounds.extend(nodes)
        final = "pool"
    else:
        outbounds.append({"type": "direct", "tag": "direct"})
        final = "direct"

    config = {
        "log": {"level": "warn", "timestamp": True},
        "inbounds": inbounds,
        "outbounds": outbounds,
        "route": {"rules": route_rules, "final": final},
    }

    args.out.parent.mkdir(parents=True, exist_ok=True)
    temporary = args.out.with_name(f".{args.out.name}.tmp")
    temporary.write_text(json.dumps(config, indent=2) + "\n")
    os.chmod(temporary, 0o600)
    temporary.replace(args.out)
    print(f"wrote {len(tags)} anytls outbounds to {args.out}")
    print(f"auto mixed inbound: {args.listen}:{args.port}")
    if balanced_urls:
        print(f"balanced urltest inbounds: {len(balanced_urls)}")
    if node_urls:
        print("node_proxies=" + ",".join(node_urls))
    selected = balanced_urls if balanced_urls else node_urls
    if selected:
        print("backfill_proxies=" + ",".join(selected))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
