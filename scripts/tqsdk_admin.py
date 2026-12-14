#!/usr/bin/env python3
"""CLI for the tqsdk-node manager/admin API.

Reads the admin token and URLs from node.toml automatically, so local operator
commands do not need to repeat secrets on the command line:

    scripts/tqsdk_admin.py status
    scripts/tqsdk_admin.py gateways list
    scripts/tqsdk_admin.py gateways create --file spec.json
    scripts/tqsdk_admin.py accounts add --file account.json
    scripts/tqsdk_admin.py accounts delete sim-test --force
    scripts/tqsdk_admin.py audit --limit 50
    scripts/tqsdk_admin.py metrics
    scripts/tqsdk_admin.py archive status

JSON payloads are never printed back with secrets; gateway/account replies come
from the node's redacted admin API.
"""

from __future__ import annotations

import argparse
import json
import os
import ssl
import sys
import tomllib
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path
from typing import Any


def derive_urls(config_path: Path | None) -> dict[str, Any]:
    data: dict[str, Any] = {}
    if config_path and config_path.exists():
        data = tomllib.loads(config_path.read_text(encoding="utf-8"))
    admin = data.get("admin", {})
    serve = data.get("serve", {})

    def local_url(bind: str, port: int, tls: bool) -> str:
        host = bind or "127.0.0.1"
        if host in ("0.0.0.0", "::", "[::]"):
            host = "127.0.0.1"
        if ":" in host and not host.startswith("["):
            host = f"[{host}]"
        return f"{'https' if tls else 'http'}://{host}:{port}"

    admin_bind = str(admin.get("bind", "127.0.0.1"))
    admin_port = int(admin.get("port", 18084))
    admin_tls = admin.get("tls") or {}
    tls_enabled = bool(admin_tls.get("cert_file") and admin_tls.get("key_file"))
    token = str(admin.get("token", ""))
    token_file = str(admin.get("token_file", "")).strip()
    if token_file:
        path = Path(token_file)
        if not path.is_absolute():
            path = (config_path.parent if config_path else Path.cwd()) / path
        try:
            token = path.read_text(encoding="utf-8").strip()
        except OSError:
            token = ""
    return {
        "admin_url": local_url(admin_bind, admin_port, tls_enabled),
        "admin_tls": admin_tls if tls_enabled else None,
        "admin_token": token,
        "node_url": local_url(
            str(serve.get("bind", "127.0.0.1")),
            int(serve.get("port", 18081)),
            False,
        ),
    }


class AdminClient:
    def __init__(
        self,
        admin_url: str,
        token: str,
        timeout: float,
        tls: dict[str, Any] | None = None,
    ):
        self.admin_url = admin_url.rstrip("/")
        self.token = token
        self.timeout = timeout
        self.ssl_context: ssl.SSLContext | None = None
        if self.admin_url.startswith("https://"):
            context = ssl.create_default_context()
            if tls:
                ca_file = str(tls.get("ca_file", "")).strip()
                cert_file = str(tls.get("cert_file", "")).strip()
                key_file = str(tls.get("key_file", "")).strip()
                if ca_file:
                    context.load_verify_locations(ca_file)
                if cert_file and key_file:
                    context.load_cert_chain(cert_file, key_file)
            self.ssl_context = context

    def request(
        self,
        method: str,
        path: str,
        body: Any = None,
        *,
        admin: bool = True,
        raw_text: bool = False,
    ) -> tuple[int, Any]:
        data = None
        headers = {"Accept": "*/*"}
        if body is not None:
            data = json.dumps(body).encode("utf-8")
            headers["Content-Type"] = "application/json"
        if admin and self.token:
            headers["x-tqsdk-admin-token"] = self.token
        request = urllib.request.Request(
            self.admin_url + path, data=data, headers=headers, method=method
        )
        try:
            with urllib.request.urlopen(
                request, timeout=self.timeout, context=self.ssl_context
            ) as response:
                text = response.read().decode("utf-8", errors="replace")
                if raw_text:
                    return response.status, text
                return response.status, json.loads(text) if text.strip() else None
        except urllib.error.HTTPError as error:
            text = error.read().decode("utf-8", errors="replace")
            try:
                parsed = json.loads(text) if text.strip() else None
            except json.JSONDecodeError:
                parsed = text
            return error.code, parsed
        except Exception as error:  # noqa: BLE001
            return 0, {"error": str(error)}


def load_json_arg(value: str) -> Any:
    if value == "-":
        return json.load(sys.stdin)
    path = Path(value)
    if path.exists():
        return json.loads(path.read_text(encoding="utf-8"))
    try:
        return json.loads(value)
    except json.JSONDecodeError as error:
        raise SystemExit(f"invalid JSON or missing file: {value}: {error}") from error


def emit(value: Any, as_json: bool = True) -> None:
    if as_json:
        if isinstance(value, str):
            print(value)
        else:
            print(json.dumps(value, ensure_ascii=False, indent=2))
    else:
        print(value)


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "-c",
        "--node-config",
        default=os.environ.get("TQSDK_NODE_CONFIG", "config/node.toml"),
        help="node.toml used to derive admin URL/token and data URL",
    )
    parser.add_argument("--admin-url", default="")
    parser.add_argument("--node-url", default="")
    parser.add_argument("--admin-token", default="")
    parser.add_argument("--timeout", type=float, default=20.0)
    parser.add_argument("--raw", action="store_true", help="print raw response text when supported")
    sub = parser.add_subparsers(dest="command", required=True)

    sub.add_parser("status", help="GET /admin/status")
    p = sub.add_parser("audit", help="GET /admin/audit")
    p.add_argument("--limit", type=int, default=100)
    sub.add_parser("metrics", help="GET /admin/metrics (Prometheus text)")

    hosts = sub.add_parser("hosts", help="manage agent hosts")
    hs = hosts.add_subparsers(dest="subcommand", required=True)
    hs.add_parser("list")
    p = hs.add_parser("add")
    p.add_argument("--file", required=True, help="JSON file or inline JSON body")
    p = hs.add_parser("delete")
    p.add_argument("id")

    gateways = sub.add_parser("gateways", help="manage gateways")
    gs = gateways.add_subparsers(dest="subcommand", required=True)
    gs.add_parser("list")
    p = gs.add_parser("get")
    p.add_argument("id")
    for name in ("create", "update"):
        p = gs.add_parser(name)
        if name == "update":
            p.add_argument("id")
        p.add_argument("--file", required=True, help="JSON file or inline JSON body")
    p = gs.add_parser("restart")
    p.add_argument("id")
    p = gs.add_parser("delete")
    p.add_argument("id")
    p.add_argument("--force", action="store_true")

    accounts = sub.add_parser("accounts", help="manage accounts")
    acs = accounts.add_subparsers(dest="subcommand", required=True)
    acs.add_parser("list")
    p = acs.add_parser("add")
    p.add_argument("--file", required=True, help="JSON file or inline JSON body")
    p = acs.add_parser("delete")
    p.add_argument("id")
    p.add_argument("--force", action="store_true")

    market = sub.add_parser("market-data", help="select shared MD gateway")
    ms = market.add_subparsers(dest="subcommand", required=True)
    p = ms.add_parser("set")
    p.add_argument("gateway")

    archive = sub.add_parser("archive", help="archive status proxy")
    asub = archive.add_subparsers(dest="subcommand", required=True)
    asub.add_parser("status")

    return parser


def main() -> int:
    parser = build_parser()
    args = parser.parse_args()
    config_path = Path(args.node_config) if args.node_config else None
    derived = derive_urls(config_path)
    admin_url = args.admin_url or derived["admin_url"]
    token = args.admin_token or derived["admin_token"]
    client = AdminClient(admin_url, token, args.timeout, derived.get("admin_tls"))

    if args.command == "status":
        status, body = client.request("GET", "/admin/status")
    elif args.command == "audit":
        status, body = client.request("GET", f"/admin/audit?limit={args.limit}")
    elif args.command == "metrics":
        status, body = client.request("GET", "/admin/metrics", raw_text=True)
    elif args.command == "hosts":
        if args.subcommand == "list":
            status, body = client.request("GET", "/admin/hosts")
        elif args.subcommand == "add":
            status, body = client.request("POST", "/admin/hosts", load_json_arg(args.file))
        else:
            status, body = client.request(
                "DELETE", f"/admin/hosts/{urllib.parse.quote(args.id)}"
            )
    elif args.command == "gateways":
        if args.subcommand == "list":
            status, body = client.request("GET", "/admin/gateways")
        elif args.subcommand == "get":
            status, body = client.request(
                "GET", f"/admin/gateways/{urllib.parse.quote(args.id)}"
            )
        elif args.subcommand == "create":
            status, body = client.request("POST", "/admin/gateways", load_json_arg(args.file))
        elif args.subcommand == "update":
            status, body = client.request(
                "PUT",
                f"/admin/gateways/{urllib.parse.quote(args.id)}",
                load_json_arg(args.file),
            )
        elif args.subcommand == "restart":
            status, body = client.request(
                "POST", f"/admin/gateways/{urllib.parse.quote(args.id)}/restart"
            )
        else:
            query = "?force=true" if args.force else ""
            status, body = client.request(
                "DELETE", f"/admin/gateways/{urllib.parse.quote(args.id)}{query}"
            )
    elif args.command == "accounts":
        if args.subcommand == "list":
            status, body = client.request("GET", "/admin/accounts")
        elif args.subcommand == "add":
            status, body = client.request("POST", "/admin/accounts", load_json_arg(args.file))
        else:
            query = "?force=true" if args.force else ""
            status, body = client.request(
                "DELETE", f"/admin/accounts/{urllib.parse.quote(args.id)}{query}"
            )
    elif args.command == "market-data":
        status, body = client.request(
            "PUT", "/admin/market-data", {"gateway": args.gateway}
        )
    elif args.command == "archive":
        status, body = client.request("GET", "/admin/archive/status")
    else:
        parser.error("unknown command")
        return 2

    if status == 0 and isinstance(body, dict) and body.get("error"):
        print(f"request failed: {body['error']}", file=sys.stderr)
        return 2
    emit(body, as_json=True)
    if status < 200 or status >= 300:
        print(f"HTTP {status}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
