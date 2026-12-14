#!/usr/bin/env python3
"""Idempotently provision local manager-mode gateways and accounts.

Reads the node admin endpoint/token from node.toml and gateway upstream settings
from config/shared/tq_md.toml and config/shared/ctp.toml. Secrets read from
ctp.toml are sent only to the local node admin API (which forwards them to the
local agent); they are never printed.

Default provisioning:
  md-tq          managed role=md  TQ market data (shared MD)
  ctp-simnow-td  managed role=td  CTP trading from shared/ctp.toml
  sim-test-td    managed role=td  local Sim trading
  default        account -> ctp-simnow-td
  sim-test       account -> sim-test-td

Existing gateways/accounts are left untouched unless --update-existing is
given, so running this script against a live deployment is safe and idempotent.
"""

from __future__ import annotations

import argparse
import json
import os
import sys
import time
import tomllib
import urllib.error
import urllib.request
from pathlib import Path
from typing import Any


def load_admin(config_path: Path) -> tuple[str, str, str]:
    data = tomllib.loads(config_path.read_text(encoding="utf-8"))
    admin = data.get("admin", {})
    serve = data.get("serve", {})
    bind = str(admin.get("bind", "127.0.0.1"))
    if bind in ("0.0.0.0", "::", "[::]"):
        bind = "127.0.0.1"
    admin_url = f"http://{bind}:{int(admin.get('port', 18084))}"
    node_bind = str(serve.get("bind", "127.0.0.1"))
    if node_bind in ("0.0.0.0", "::", "[::]"):
        node_bind = "127.0.0.1"
    node_url = f"http://{node_bind}:{int(serve.get('port', 18081))}"
    token = str(admin.get("token", ""))
    token_file = str(admin.get("token_file", "")).strip()
    if token_file:
        token_path = Path(token_file)
        if not token_path.is_absolute():
            token_path = config_path.parent / token_path
        token = token_path.read_text(encoding="utf-8").strip()
    if not token:
        raise SystemExit("admin token is not configured in node.toml")
    return admin_url, token, node_url


def request(
    method: str,
    url: str,
    token: str | None = None,
    body: Any = None,
    timeout: float = 20.0,
) -> tuple[int, Any]:
    data = json.dumps(body).encode("utf-8") if body is not None else None
    headers = {"Accept": "application/json"}
    if data is not None:
        headers["Content-Type"] = "application/json"
    if token:
        headers["x-tqsdk-admin-token"] = token
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as response:
            raw = response.read().decode("utf-8", errors="replace")
            return response.status, json.loads(raw) if raw.strip() else None
    except urllib.error.HTTPError as error:
        raw = error.read().decode("utf-8", errors="replace")
        try:
            parsed = json.loads(raw) if raw.strip() else None
        except json.JSONDecodeError:
            parsed = raw
        return error.code, parsed
    except Exception as error:  # noqa: BLE001
        return 0, {"error": str(error)}


def load_toml(path: Path) -> dict[str, Any]:
    if not path.exists():
        return {}
    return tomllib.loads(path.read_text(encoding="utf-8"))


def wait_gateway(
    admin_url: str, token: str, gateway_id: str, timeout: float
) -> dict[str, Any] | None:
    deadline = time.monotonic() + timeout
    last = None
    while time.monotonic() < deadline:
        status, body = request(
            "GET", f"{admin_url}/admin/gateways/{gateway_id}", token
        )
        last = body
        if status == 200 and isinstance(body, dict) and body.get("state") == "running":
            return body
        time.sleep(0.25)
    return last if isinstance(last, dict) else None


def wait_ready(node_url: str, account: str, timeout: float) -> bool:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        status, body = request("GET", f"{node_url}/readyz?account={account}")
        if status == 200 and isinstance(body, dict) and body.get("ready"):
            return True
        time.sleep(0.5)
    return False


def ensure_gateway(
    admin_url: str,
    token: str,
    payload: dict[str, Any],
    existing: set[str],
    update_existing: bool,
    dry_run: bool,
    wait_timeout: float,
) -> None:
    gateway_id = payload["spec"]["id"]
    if gateway_id in existing and not update_existing:
        print(f"gateway {gateway_id}: exists, skipping")
        return
    if dry_run:
        print(f"gateway {gateway_id}: would {'update' if gateway_id in existing else 'create'}")
        return
    if gateway_id in existing:
        status, body = request(
            "PUT",
            f"{admin_url}/admin/gateways/{gateway_id}",
            token,
            payload,
        )
    else:
        status, body = request(
            "POST",
            f"{admin_url}/admin/gateways",
            token,
            payload,
        )
    if status != 200:
        raise SystemExit(
            f"gateway {gateway_id} {'update' if gateway_id in existing else 'create'} "
            f"failed: HTTP {status} {body}"
        )
    state = wait_gateway(admin_url, token, gateway_id, wait_timeout)
    if not state or state.get("state") != "running":
        raise SystemExit(f"gateway {gateway_id} did not reach running: {state}")
    print(f"gateway {gateway_id}: running pid={state.get('pid')}")
    existing.add(gateway_id)


def ensure_account(
    admin_url: str,
    token: str,
    accounts: dict[str, dict[str, Any]],
    account_id: str,
    td_gateway: str,
    label: str,
    dry_run: bool,
) -> None:
    if account_id in accounts:
        print(f"account {account_id}: exists (td_gateway={accounts[account_id].get('td_gateway')}), skipping")
        return
    if dry_run:
        print(f"account {account_id}: would bind -> {td_gateway}")
        return
    status, body = request(
        "POST",
        f"{admin_url}/admin/accounts",
        token,
        {"id": account_id, "td_gateway": td_gateway, "label": label},
    )
    if status != 200:
        raise SystemExit(f"account {account_id} create failed: HTTP {status} {body}")
    print(f"account {account_id}: created -> {td_gateway}")
    accounts[account_id] = body


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "-c",
        "--node-config",
        default=os.environ.get(
            "TQSDK_NODE_CONFIG", "/home/hnlcf/Applications/tqsdk/config/node.toml"
        ),
    )
    parser.add_argument(
        "--shared-dir",
        default="",
        help="optional legacy directory containing tq_md.toml/ctp.toml for migration",
    )
    parser.add_argument(
        "--ctp-json",
        default="",
        help="managed CTP gateway request JSON (e.g. config/manager/td-ctp-gateway.example.json with real credentials)",
    )
    parser.add_argument("--skip-ctp", action="store_true")
    parser.add_argument("--skip-sim", action="store_true")
    parser.add_argument("--skip-md", action="store_true")
    parser.add_argument("--no-accounts", action="store_true")
    parser.add_argument("--update-existing", action="store_true")
    parser.add_argument("--dry-run", action="store_true")
    parser.add_argument("--wait-timeout", type=float, default=30.0)
    parser.add_argument("--ready-timeout", type=float, default=120.0)
    args = parser.parse_args()

    config_path = Path(args.node_config)
    admin_url, token, node_url = load_admin(config_path)
    shared_dir = Path(args.shared_dir) if args.shared_dir else None

    status, gateways_body = request("GET", f"{admin_url}/admin/gateways", token)
    if status != 200 or not isinstance(gateways_body, dict):
        raise SystemExit(f"read gateways failed: HTTP {status} {gateways_body}")
    existing_gateways = {
        item.get("id") for item in gateways_body.get("gateways", []) if isinstance(item, dict)
    }
    status, accounts_body = request("GET", f"{admin_url}/admin/accounts", token)
    if status != 200 or not isinstance(accounts_body, dict):
        raise SystemExit(f"read accounts failed: HTTP {status} {accounts_body}")
    accounts = {
        item.get("id"): item
        for item in accounts_body.get("accounts", [])
        if isinstance(item, dict)
    }

    md_tq: dict[str, Any] = {}
    if not args.skip_md:
        if shared_dir is not None:
            tq_md = load_toml(shared_dir / "tq_md.toml")
            md_tq = tq_md.get("md", {}).get("tq", {})
        md_payload = {
            "mode": "managed",
            "host": "local",
            "spec": {
                "id": "md-tq",
                "role": "md",
                "md_kind": "tq",
                "td_kind": "none",
                "tq_md": {
                    "host": str(md_tq.get("host", "openmd.shinnytech.com")),
                    "port": str(md_tq.get("port", "443")),
                    "path": str(md_tq.get("path", "/t/md/front/mobile")),
                },
            },
        }
        ensure_gateway(
            admin_url,
            token,
            md_payload,
            existing_gateways,
            args.update_existing,
            args.dry_run,
            args.wait_timeout,
        )

    ctp_created = False
    ctp_payload = None
    if not args.skip_ctp:
        if args.ctp_json:
            ctp_payload = json.loads(Path(args.ctp_json).read_text(encoding="utf-8"))
        elif shared_dir is not None and (shared_dir / "ctp.toml").exists():
            ctp = load_toml(shared_dir / "ctp.toml").get("td", {}).get("ctp", {})
            if ctp.get("md_front") and ctp.get("td_front"):
                ctp_payload = {
                    "mode": "managed",
                    "host": "local",
                    "spec": {
                        "id": "ctp-simnow-td",
                        "role": "td",
                        "md_kind": "none",
                        "td_kind": "ctp",
                        "ctp": {
                            "md_front": str(ctp.get("md_front", "")),
                            "td_front": str(ctp.get("td_front", "")),
                            "broker_id": str(ctp.get("broker_id", "")),
                            "user_id": str(ctp.get("user_id", "")),
                            "password": str(ctp.get("password", "")),
                            "auth_code": str(ctp.get("auth_code", "")),
                            "app_id": str(ctp.get("app_id", "")),
                            "order_interval_ms": int(ctp.get("order_interval_ms", 100)),
                        },
                    },
                }
        if ctp_payload is None:
            print("ctp gateway: provide --ctp-json (recommended) or --shared-dir for legacy migration; skipping")
        else:
            before = ctp_payload["spec"]["id"] in existing_gateways
            ensure_gateway(
                admin_url,
                token,
                ctp_payload,
                existing_gateways,
                args.update_existing,
                args.dry_run,
                args.wait_timeout,
            )
            ctp_created = not before

    sim_created = False
    if not args.skip_sim:
        sim_payload = {
            "mode": "managed",
            "host": "local",
            "spec": {
                "id": "sim-test-td",
                "role": "td",
                "md_kind": "none",
                "td_kind": "sim",
                "sim_td": {
                    "initial_balance": 1000000.0,
                    "specs": {
                        "SHFE.rb2701": {
                            "volume_multiple": 10.0,
                            "price_tick": 1.0,
                            "margin_rate": 0.1,
                        }
                    },
                    "last_prices": {"SHFE.rb2701": 3800.0},
                },
            },
        }
        before = "sim-test-td" in existing_gateways
        ensure_gateway(
            admin_url,
            token,
            sim_payload,
            existing_gateways,
            args.update_existing,
            args.dry_run,
            args.wait_timeout,
        )
        sim_created = not before

    if not args.no_accounts:
        if "ctp-simnow-td" in existing_gateways:
            ensure_account(
                admin_url,
                token,
                accounts,
                "default",
                "ctp-simnow-td",
                "SimNow CTP",
                args.dry_run,
            )
        if "sim-test-td" in existing_gateways:
            ensure_account(
                admin_url,
                token,
                accounts,
                "sim-test",
                "sim-test-td",
                "Local Sim Test",
                args.dry_run,
            )

    if not args.dry_run:
        for account_id in ("default", "sim-test"):
            if account_id in accounts:
                ok = wait_ready(node_url, account_id, args.ready_timeout)
                print(f"account {account_id}: ready={ok}")
                if not ok:
                    raise SystemExit(f"account {account_id} did not become ready")
        status, final = request("GET", f"{admin_url}/admin/status", token)
        if status == 200 and isinstance(final, dict):
            print(
                "manager: "
                + json.dumps(
                    {
                        "shared_md_gateway": final.get("shared_md_gateway"),
                        "hosts": final.get("hosts"),
                        "gateways": final.get("gateways"),
                        "accounts": final.get("accounts"),
                    },
                    ensure_ascii=False,
                )
            )
    return 0


if __name__ == "__main__":
    sys.exit(main())
