#!/usr/bin/env python3
"""Local manager-mode end-to-end smoke test for tqsdk-node.

Exercises the new topology on a running local deployment:

- node admin API auth and status
- shared MD gateway + multiple TD gateways/accounts
- real default account read-only + settlement endpoints
- local Sim account order/cancel/reject flow
- WebSocket subscription through an explicitly selected account
- archive status proxy
- dynamic managed gateway/account create, restart and delete via tqsdk-agent

Only the temporary Sim gateway/account is created and removed by this script.
The configured real account is never used for order placement.
"""

from __future__ import annotations

import argparse
import asyncio
import json
import math
import os
import sys
import time
import tomllib
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import asdict, dataclass, field
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

try:
    import websockets  # type: ignore
except Exception:  # pragma: no cover - optional dependency
    websockets = None

PASS = "PASS"
FAIL = "FAIL"
WARN = "WARN"


def utc_now() -> str:
    return datetime.now(timezone.utc).isoformat(timespec="seconds")


def finite(value: Any) -> float | None:
    if isinstance(value, bool):
        return None
    try:
        number = float(value)
    except (TypeError, ValueError):
        return None
    return number if math.isfinite(number) else None


@dataclass
class Check:
    name: str
    status: str
    detail: str = ""
    evidence: Any = None


@dataclass
class Report:
    started_at: str = field(default_factory=utc_now)
    finished_at: str = ""
    node_url: str = ""
    admin_url: str = ""
    checks: list[Check] = field(default_factory=list)

    def add(self, name: str, status: str, detail: str = "", evidence: Any = None) -> None:
        self.checks.append(Check(name, status, detail, evidence))

    def failed(self) -> bool:
        return any(check.status == FAIL for check in self.checks)

    def counts(self) -> dict[str, int]:
        counts = {PASS: 0, FAIL: 0, WARN: 0}
        for check in self.checks:
            counts[check.status] = counts.get(check.status, 0) + 1
        return counts


class NodeConfig:
    def __init__(self, path: Path):
        data = tomllib.loads(path.read_text())
        admin = data.get("admin", {})
        serve = data.get("serve", {})
        self.admin_bind = str(admin.get("bind", "127.0.0.1"))
        self.admin_port = int(admin.get("port", 18084))
        token = str(admin.get("token", ""))
        token_file = str(admin.get("token_file", "")).strip()
        if token_file:
            token_path = Path(token_file)
            if not token_path.is_absolute():
                token_path = path.parent / token_path
            try:
                token = token_path.read_text(encoding="utf-8").strip()
            except OSError:
                token = ""
        self.admin_token = token
        self.node_bind = str(serve.get("bind", "127.0.0.1"))
        self.node_port = int(serve.get("port", 18081))

    @staticmethod
    def loopback_url(bind: str, port: int) -> str:
        host = bind.strip()
        if host in ("", "0.0.0.0", "::", "[::]"):
            host = "127.0.0.1"
        if ":" in host and not host.startswith("["):
            host = f"[{host}]"
        return f"http://{host}:{port}"


class Http:
    def __init__(self, timeout: float):
        self.timeout = timeout

    def request(
        self,
        method: str,
        url: str,
        body: Any = None,
        headers: dict[str, str] | None = None,
    ) -> tuple[int, Any, str]:
        data = None
        request_headers = dict(headers or {})
        if body is not None:
            data = json.dumps(body).encode()
            request_headers.setdefault("Content-Type", "application/json")
        request = urllib.request.Request(url, data=data, method=method, headers=request_headers)
        try:
            with urllib.request.urlopen(request, timeout=self.timeout) as response:
                raw = response.read().decode("utf-8", errors="replace")
                return response.status, parse_json(raw), raw
        except urllib.error.HTTPError as error:
            raw = error.read().decode("utf-8", errors="replace")
            return error.code, parse_json(raw), raw
        except Exception as error:  # noqa: BLE001
            return 0, None, str(error)

    def node(self, method: str, path: str, body: Any = None) -> tuple[int, Any, str]:
        return self.request(method, self.node_url + path, body)

    def admin(self, method: str, path: str, body: Any = None) -> tuple[int, Any, str]:
        headers = {"x-tqsdk-admin-token": self.admin_token}
        return self.request(method, self.admin_url + path, body, headers)

    node_url = ""
    admin_url = ""
    admin_token = ""


def parse_json(raw: str) -> Any:
    if not raw.strip():
        return None
    try:
        return json.loads(raw)
    except json.JSONDecodeError:
        return raw


class Smoke:
    def __init__(self, args: argparse.Namespace):
        self.args = args
        cfg = NodeConfig(Path(args.node_config)) if args.node_config else None
        if args.node_url:
            node_url = args.node_url.rstrip("/")
        elif cfg:
            node_url = cfg.loopback_url(cfg.node_bind, cfg.node_port)
        else:
            node_url = "http://127.0.0.1:18081"
        if args.admin_url:
            admin_url = args.admin_url.rstrip("/")
        elif cfg:
            admin_url = cfg.loopback_url(cfg.admin_bind, cfg.admin_port)
        else:
            admin_url = "http://127.0.0.1:18084"
        admin_token = args.admin_token or (cfg.admin_token if cfg else "")
        self.http = Http(args.timeout)
        self.http.node_url = node_url
        self.http.admin_url = admin_url
        self.http.admin_token = admin_token
        self.admin_token = admin_token
        self.report = Report(node_url=node_url, admin_url=admin_url)

    def check(self, name: str, ok: bool, detail: str, evidence: Any = None, *, warn: bool = False) -> None:
        status = PASS if ok else (WARN if warn else FAIL)
        self.report.add(name, status, detail, evidence)

    def wait_ready(self, account: str, timeout: float) -> bool:
        deadline = time.monotonic() + timeout
        last: Any = None
        while time.monotonic() < deadline:
            status, body, _ = self.http.node("GET", f"/readyz?account={urllib.parse.quote(account)}")
            last = {"http": status, "body": body}
            if status == 200 and isinstance(body, dict) and body.get("ready"):
                return True
            time.sleep(0.5)
        self.report.add(f"ready.{account}", FAIL, f"未在 {timeout:.0f}s 内 ready", last)
        return False

    def run(self) -> int:
        try:
            self.check_admin()
            self.check_admin_views()
            default_ready = self.wait_ready(self.args.real_account, self.args.ready_timeout)
            if default_ready:
                self.report.add(f"ready.{self.args.real_account}", PASS, "ready=true")
            sim_ready = self.wait_ready(self.args.sim_account, self.args.ready_timeout)
            if sim_ready:
                self.report.add(f"ready.{self.args.sim_account}", PASS, "ready=true")
            self.check_shared_md_quotes()
            self.check_account_isolation()
            if default_ready:
                self.check_real_account()
            if sim_ready:
                self.check_sim_orders()
                self.check_websocket()
            self.check_archive()
            if not self.args.skip_dynamic:
                self.check_dynamic_lifecycle()
        finally:
            self.report.finished_at = utc_now()
            self.write_report()
        return 0 if not self.report.failed() else 1

    def check_admin(self) -> None:
        if not self.admin_token:
            self.check("admin.auth", False, "admin token 未配置")
            return
        status, _, _ = self.http.request("GET", self.http.admin_url + "/admin/status")
        self.check("admin.auth.required", status == 401, f"missing token HTTP {status}")
        status, body, _ = self.http.admin("GET", "/admin/status")
        ok = status == 200 and isinstance(body, dict) and body.get("ok") is True
        self.check("admin.status", ok, f"HTTP {status}", body)

    def check_admin_views(self) -> None:
        status, hosts, _ = self.http.admin("GET", "/admin/hosts")
        ok = status == 200 and isinstance(hosts, dict) and isinstance(hosts.get("hosts"), list)
        self.check("admin.hosts", ok, f"HTTP {status}", hosts)
        if ok:
            ids = [host.get("id") for host in hosts["hosts"]]
            self.check("admin.hosts.has_local", "local" in ids, f"hosts={ids}")

        status, gateways, _ = self.http.admin("GET", "/admin/gateways")
        ok = status == 200 and isinstance(gateways, dict) and isinstance(gateways.get("gateways"), list)
        self.check("admin.gateways", ok, f"HTTP {status}", gateways)
        if ok:
            by_id = {gw.get("id"): gw for gw in gateways["gateways"]}
            for gateway_id in self.args.required_gateways:
                gw = by_id.get(gateway_id)
                state = gw.get("state") if isinstance(gw, dict) else None
                self.check(
                    f"admin.gateway.{gateway_id}",
                    isinstance(gw, dict) and state in ("running", "external"),
                    f"state={state}",
                    gw,
                )

        status, accounts, _ = self.http.admin("GET", "/admin/accounts")
        ok = status == 200 and isinstance(accounts, dict) and isinstance(accounts.get("accounts"), list)
        self.check("admin.accounts", ok, f"HTTP {status}", accounts)
        if ok:
            ids = {account.get("id") for account in accounts["accounts"]}
            for account in (self.args.real_account, self.args.sim_account):
                self.check(f"admin.accounts.{account}", account in ids, f"accounts={sorted(ids)}")
            self.check(
                "admin.primary_account",
                accounts.get("default") == self.args.real_account,
                f"default={accounts.get('default')}",
            )

    def check_shared_md_quotes(self) -> None:
        symbol = self.args.symbol
        encoded = urllib.parse.quote(symbol, safe="")
        deadline = time.monotonic() + self.args.quote_timeout
        seen: dict[str, float] = {}
        while time.monotonic() < deadline:
            for account in (self.args.real_account, self.args.sim_account):
                status, body, _ = self.http.node(
                    "GET", f"/quote/{encoded}?account={urllib.parse.quote(account)}"
                )
                if status == 200 and isinstance(body, dict):
                    last = finite(body.get("last_price"))
                    if last is not None:
                        seen[account] = last
            if len(seen) == 2:
                break
            time.sleep(0.5)
        self.check(
            "shared_md.quote",
            len(seen) == 2,
            f"last_prices={seen}",
            seen,
        )

    def check_account_isolation(self) -> None:
        balances: dict[str, Any] = {}
        for account in (self.args.real_account, self.args.sim_account):
            status, body, _ = self.http.node(
                "GET", f"/account?account={urllib.parse.quote(account)}"
            )
            if status == 200 and isinstance(body, dict):
                balances[account] = {
                    "balance": finite(body.get("balance")),
                    "available": finite(body.get("available")),
                }
        real = balances.get(self.args.real_account, {})
        sim = balances.get(self.args.sim_account, {})
        ok = (
            isinstance(real.get("balance"), float)
            and isinstance(sim.get("balance"), float)
            and real["balance"] != sim["balance"]
        )
        self.check("accounts.isolation", ok, f"balances={balances}", balances)

    def check_real_account(self) -> None:
        account = urllib.parse.quote(self.args.real_account)
        for path, name, kind in (
            (f"/positions?account={account}", "real.positions", "positions"),
            (f"/orders?account={account}", "real.orders", "orders"),
            (f"/trades?account={account}", "real.trades", "trades"),
        ):
            status, body, _ = self.http.node("GET", path)
            ok = status == 200 and isinstance(body, dict) and isinstance(body.get(kind), dict)
            self.check(name, ok, f"HTTP {status}")

        status, body, _ = self.http.node(
            "GET", f"/settlement/confirm-status?account={account}"
        )
        ok = status == 200 and isinstance(body, dict) and (
            "confirmed" in body or "confirm_status" in body or "confirm_date" in body
        )
        self.check("real.settlement.confirm_status", ok, f"HTTP {status}", body)

        status, body, _ = self.http.node("GET", f"/settlement?account={account}")
        ok = status == 200 and isinstance(body, dict) and (
            ("content" in body and isinstance(body.get("content"), str))
            or "settlement_id" in body
            or "trading_day" in body
        )
        self.check(
            "real.settlement.query",
            ok,
            f"HTTP {status} keys={sorted(body.keys()) if isinstance(body, dict) else type(body).__name__}",
        )

    def check_sim_orders(self) -> None:
        account = urllib.parse.quote(self.args.sim_account)
        symbol = self.args.symbol
        encoded = urllib.parse.quote(symbol, safe="")
        quote: dict[str, Any] = {}
        deadline = time.monotonic() + self.args.quote_timeout
        while time.monotonic() < deadline:
            status, body, _ = self.http.node("GET", f"/quote/{encoded}?account={account}")
            if status == 200 and isinstance(body, dict) and finite(body.get("last_price")) is not None:
                quote = body
                break
            time.sleep(0.25)
        last = finite(quote.get("last_price"))
        if last is None:
            self.check("sim.orders.prepare", False, "无法获得行情最新价")
            return
        tick = finite(quote.get("price_tick")) or 1.0
        limit_price = max(tick, math.floor((last * 0.8) / tick) * tick)
        payload = {
            "instrument_id": symbol,
            "direction": "BUY",
            "offset": "OPEN",
            "price_type": "LIMIT",
            "time_cond": "GFD",
            "volume_cond": "ANY",
            "volume": 1,
            "limit_price": limit_price,
        }
        status, ack, _ = self.http.node("POST", f"/order?account={account}", payload)
        order_id = str(ack.get("order_id") or "") if isinstance(ack, dict) else ""
        ok = status == 200 and isinstance(ack, dict) and ack.get("success") is True and bool(order_id)
        self.check("sim.order.submit", ok, f"HTTP {status} limit={limit_price}", ack)
        if not ok:
            return

        time.sleep(0.3)
        status, orders, _ = self.http.node("GET", f"/orders?account={account}")
        order = orders.get("orders", {}).get(order_id) if isinstance(orders, dict) else None
        alive = isinstance(order, dict) and not order.get("is_error") and not order.get("is_dead")
        self.check("sim.order.alive", alive, f"order={order}", order)

        status, cancel, _ = self.http.node("DELETE", f"/order/{urllib.parse.quote(order_id)}?account={account}")
        cancel_ok = status == 200 and isinstance(cancel, dict) and cancel.get("success") is True
        self.check("sim.order.cancel.ack", cancel_ok, f"HTTP {status}", cancel)
        deadline = time.monotonic() + 10.0
        final_order = order
        while time.monotonic() < deadline:
            _, orders, _ = self.http.node("GET", f"/orders?account={account}")
            candidate = orders.get("orders", {}).get(order_id) if isinstance(orders, dict) else None
            if isinstance(candidate, dict):
                final_order = candidate
                if candidate.get("is_dead") or str(candidate.get("status")) == "FINISHED":
                    break
            time.sleep(0.2)
        dead = isinstance(final_order, dict) and (
            final_order.get("is_dead") or str(final_order.get("status")) == "FINISHED"
        )
        self.check("sim.order.canceled", dead, f"status={final_order.get('status') if isinstance(final_order, dict) else None}", final_order)

        bad_payload = dict(payload, volume=0)
        status, bad, _ = self.http.node("POST", f"/order?account={account}", bad_payload)
        rejected = status == 200 and isinstance(bad, dict) and bad.get("success") is False
        self.check("sim.order.reject_zero_volume", rejected, f"HTTP {status}", bad)

    def check_websocket(self) -> None:
        if websockets is None:
            self.report.add("sim.websocket", WARN, "Python websockets 未安装")
            return
        base = self.http.node_url.replace("http://", "ws://").replace("https://", "wss://")
        url = f"{base}/stream?account={urllib.parse.quote(self.args.sim_account)}"

        async def probe() -> tuple[bool, str, Any]:
            async with websockets.connect(url, open_timeout=self.args.timeout) as socket:
                await socket.send(
                    json.dumps(
                        {
                            "op": "subscribe",
                            "symbols": [self.args.symbol],
                            "klines": [],
                            "topics": [],
                        }
                    )
                )
                deadline = asyncio.get_running_loop().time() + self.args.timeout
                seen: list[Any] = []
                while asyncio.get_running_loop().time() < deadline:
                    remaining = max(0.1, deadline - asyncio.get_running_loop().time())
                    raw = await asyncio.wait_for(socket.recv(), timeout=remaining)
                    message = parse_json(raw)
                    seen.append(message)
                    if isinstance(message, dict) and message.get("type") in ("subscribed", "snapshot"):
                        return True, f"收到 {message.get('type')}，共 {len(seen)} 条", seen[-3:]
                    if isinstance(message, dict) and message.get("type") == "error":
                        return False, f"WS error: {message}", seen[-3:]
                return False, "未收到 subscribed/snapshot", seen[-3:]

        try:
            ok, detail, evidence = asyncio.run(probe())
        except Exception as error:  # noqa: BLE001
            ok, detail, evidence = False, f"WS 异常: {error}", None
        self.check("sim.websocket", ok, detail, evidence)

    def check_archive(self) -> None:
        status, body, _ = self.http.admin("GET", "/admin/archive/status")
        ok = status == 200 and isinstance(body, dict) and body.get("health") is not None
        self.check("archive.status", ok, f"HTTP {status}", body)

    def check_dynamic_lifecycle(self) -> None:
        suffix = str(int(time.time()))
        gateway_id = f"sim-dynamic-{suffix}-td"
        account_id = f"sim-dynamic-{suffix}"
        spec = {
            "mode": "managed",
            "host": "local",
            "spec": {
                "id": gateway_id,
                "role": "td",
                "md_kind": "none",
                "td_kind": "sim",
                "sim_td": {
                    "initial_balance": 777777.0,
                    "specs": {
                        self.args.symbol: {
                            "volume_multiple": 10.0,
                            "price_tick": 1.0,
                            "margin_rate": 0.1,
                        }
                    },
                    "last_prices": {self.args.symbol: 3800.0},
                },
            },
        }
        created_account = False
        created_gateway = False
        try:
            status, body, _ = self.http.admin("POST", "/admin/gateways", spec)
            created_gateway = status == 200 and isinstance(body, dict) and body.get("id") == gateway_id
            self.check("dynamic.gateway.create", created_gateway, f"HTTP {status}", body)

            deadline = time.monotonic() + 30.0
            state = None
            while time.monotonic() < deadline:
                status, body, _ = self.http.admin(
                    "GET", f"/admin/gateways/{urllib.parse.quote(gateway_id)}"
                )
                if status == 200 and isinstance(body, dict):
                    state = body.get("state")
                    if state == "running":
                        break
                time.sleep(0.25)
            self.check("dynamic.gateway.running", state == "running", f"state={state}", body)

            account_request = {
                "id": account_id,
                "td_gateway": gateway_id,
                "label": "Dynamic Local Sim",
            }
            status, body, _ = self.http.admin("POST", "/admin/accounts", account_request)
            created_account = status == 200 and isinstance(body, dict) and body.get("id") == account_id
            self.check("dynamic.account.create", created_account, f"HTTP {status}", body)

            ready = self.wait_ready(account_id, 30.0)
            if ready:
                self.report.add("dynamic.account.ready", PASS, "ready=true")
                status, account_body, _ = self.http.node(
                    "GET", f"/account?account={urllib.parse.quote(account_id)}"
                )
                balance = finite(account_body.get("balance")) if isinstance(account_body, dict) else None
                self.check(
                    "dynamic.account.balance",
                    status == 200 and balance == 777777.0,
                    f"balance={balance} HTTP {status}",
                    account_body,
                )

                status, before, _ = self.http.admin(
                    "GET", f"/admin/gateways/{urllib.parse.quote(gateway_id)}"
                )
                before_pid = before.get("pid") if isinstance(before, dict) else None
                status, restart_body, _ = self.http.admin(
                    "POST", f"/admin/gateways/{urllib.parse.quote(gateway_id)}/restart"
                )
                restart_ok = status == 200 and isinstance(restart_body, dict)
                self.check("dynamic.gateway.restart", restart_ok, f"HTTP {status}", restart_body)
                time.sleep(0.5)
                ready_after_restart = self.wait_ready(account_id, 30.0)
                if ready_after_restart:
                    self.report.add("dynamic.account.ready_after_restart", PASS, "ready=true")
                status, after, _ = self.http.admin(
                    "GET", f"/admin/gateways/{urllib.parse.quote(gateway_id)}"
                )
                after_pid = after.get("pid") if isinstance(after, dict) else None
                self.check(
                    "dynamic.gateway.restarted_pid",
                    isinstance(after_pid, int) and (before_pid is None or after_pid != before_pid),
                    f"pid {before_pid} -> {after_pid}",
                )
        finally:
            if created_account:
                status, body, _ = self.http.admin(
                    "DELETE", f"/admin/accounts/{urllib.parse.quote(account_id)}?force=true"
                )
                self.check("dynamic.account.delete", status == 200, f"HTTP {status}", body)
            if created_gateway:
                status, body, _ = self.http.admin(
                    "DELETE", f"/admin/gateways/{urllib.parse.quote(gateway_id)}"
                )
                self.check("dynamic.gateway.delete", status == 200, f"HTTP {status}", body)
            status, _, _ = self.http.node(
                "GET", f"/readyz?account={urllib.parse.quote(account_id)}"
            )
            if created_account:
                self.check("dynamic.account.removed", status == 404, f"HTTP {status}")

    def write_report(self) -> None:
        if not self.args.report_dir:
            return
        report_dir = Path(self.args.report_dir)
        report_dir.mkdir(parents=True, exist_ok=True)
        stamp = datetime.now().strftime("%Y%m%d_%H%M%S")
        json_path = report_dir / f"manager_local_smoke_{stamp}.json"
        md_path = report_dir / f"manager_local_smoke_{stamp}.md"
        counts = self.report.counts()
        payload = {
            "report": {
                **{key: value for key, value in asdict(self.report).items() if key != "checks"},
                "summary": counts,
            },
            "checks": [asdict(check) for check in self.report.checks],
        }
        json_path.write_text(json.dumps(payload, ensure_ascii=False, indent=2))
        lines = [
            "# Manager local smoke report",
            "",
            f"- Node: `{self.report.node_url}`",
            f"- Admin: `{self.report.admin_url}`",
            f"- Started: `{self.report.started_at}`",
            f"- Finished: `{self.report.finished_at}`",
            "",
            "## Summary",
            "",
            f"- PASS: {counts.get(PASS, 0)}",
            f"- FAIL: {counts.get(FAIL, 0)}",
            f"- WARN: {counts.get(WARN, 0)}",
            "",
            "## Checks",
            "",
            "| Status | Check | Detail |",
            "|---|---|---|",
        ]
        for check in self.report.checks:
            detail = str(check.detail).replace("|", "\\|").replace("\n", " ")[:500]
            lines.append(f"| {check.status} | `{check.name}` | {detail} |")
        md_path.write_text("\n".join(lines) + "\n")

    def print_summary(self) -> None:
        counts = self.report.counts()
        print(
            f"manager smoke: PASS={counts.get(PASS, 0)} FAIL={counts.get(FAIL, 0)} "
            f"WARN={counts.get(WARN, 0)}"
        )
        for check in self.report.checks:
            if check.status != PASS:
                print(f"  {check.status} {check.name}: {check.detail}")


class Parser(argparse.ArgumentParser):
    pass


def parse_args() -> argparse.Namespace:
    parser = Parser(description=__doc__)
    parser.add_argument("--node-config", default="config/node.toml", help="node TOML config for URLs/token")
    parser.add_argument("--node-url", default="", help="override node URL")
    parser.add_argument("--admin-url", default="", help="override admin URL")
    parser.add_argument("--admin-token", default="", help="override admin token")
    parser.add_argument("--real-account", default="default")
    parser.add_argument("--sim-account", default="sim-test")
    parser.add_argument("--symbol", default="SHFE.rb2701")
    parser.add_argument("--required-gateway", action="append", dest="required_gateways", default=[])
    parser.add_argument("--skip-dynamic", action="store_true")
    parser.add_argument("--ready-timeout", type=float, default=120.0)
    parser.add_argument("--quote-timeout", type=float, default=30.0)
    parser.add_argument("--timeout", type=float, default=15.0)
    parser.add_argument("--report-dir", default="logs/manager_local_smoke")
    args = parser.parse_args()
    if not args.required_gateways:
        args.required_gateways = ["md-tq", "ctp-simnow-td", "sim-test-td"]
    return args


def main() -> int:
    args = parse_args()
    smoke = Smoke(args)
    try:
        code = smoke.run()
    finally:
        smoke.print_summary()
    return code


if __name__ == "__main__":
    sys.exit(main())
