#!/usr/bin/env python3
"""CTP 交易时段 soak。

CTP 交易账户在每日结算时会预期断开，不能用连续 24h 在线判断可靠性。本工具
按交易时段采样 /readyz、account、positions、orders，把结算/闭市期间的断线
标记为 expected，把交易时段内的断线单独计为 unexpected。

可独立使用（连接已运行的 node）：
    python3 scripts/ctp_session_soak.py --node-url http://127.0.0.1:18081 \
        --duration 21600 --out artifacts/ctp_session_soak.jsonl

脚本只连接已部署运行的 node，不负责启动或停止 gateway/node 进程。

脚本只读，不下单；每天交易时段可分别运行，跨结算断线由 expected 字段记录。
"""
from __future__ import annotations

import argparse
import json
import os
import signal
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

ROOT = Path(__file__).resolve().parent.parent


def http_json(base: str, path: str, timeout: float = 5.0) -> tuple[int, Any]:
    request = urllib.request.Request(base.rstrip("/") + path, headers={"Accept": "application/json"})
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            raw = response.read()
            return response.status, json.loads(raw) if raw else {}
    except urllib.error.HTTPError as exc:
        raw = exc.read()
        try:
            body = json.loads(raw) if raw else {}
        except json.JSONDecodeError:
            body = {"error": raw.decode("utf-8", "replace")}
        return exc.code, body
    except (urllib.error.URLError, TimeoutError, OSError) as exc:
        return 0, {"error": str(exc)}


def iso_now() -> str:
    return datetime.now(timezone.utc).astimezone().isoformat(timespec="seconds")


def scoped_path(path: str, account: str) -> str:
    if not account:
        return path
    separator = "&" if "?" in path else "?"
    return f"{path}{separator}account={urllib.parse.quote(account)}"


class Runner:
    def __init__(self, args: argparse.Namespace):
        self.args = args
        self.stop = False
        self.rows: list[dict[str, Any]] = []
        self.expected_gaps = 0
        self.unexpected_gaps = 0
        self.accounts = [item.strip() for item in args.accounts.split(",") if item.strip()] or ["default"]
        self.account_state: dict[str, dict[str, Any]] = {}
        self.account_gaps: dict[str, dict[str, int]] = {
            account: {"expected": 0, "unexpected": 0} for account in self.accounts
        }
        self.out_file: Any = None

    def handle_signal(self, _signum: int, _frame: Any) -> None:
        self.stop = True

    def wait_initial(self) -> bool:
        deadline = time.monotonic() + self.args.startup_timeout
        while time.monotonic() < deadline and not self.stop:
            states: dict[str, Any] = {}
            all_ready = True
            for account in self.accounts:
                status, body = http_json(
                    self.args.node_url, scoped_path("/readyz", account), 2.0
                )
                td = body.get("td", {}) if isinstance(body, dict) else {}
                expected = bool(td.get("expected_disconnect"))
                # /readyz returns 503 while not ready; an expected
                # settlement/closed disconnect is still a valid soak start state.
                acceptable = status in (200, 503) and (
                    bool(body.get("ready")) if isinstance(body, dict) else False
                )
                acceptable = acceptable or (status in (200, 503) and expected)
                states[account] = {
                    "status": status,
                    "ready": bool(body.get("ready")) if isinstance(body, dict) else False,
                    "phase": td.get("phase", "unknown"),
                    "expected_disconnect": expected,
                }
                all_ready = all_ready and acceptable
            if all_ready:
                print(
                    json.dumps(
                        {"initial_ready": True, "accounts": states},
                        ensure_ascii=False,
                    ),
                    flush=True,
                )
                return True
            time.sleep(1)
        print(json.dumps({"initial_ready": False}), flush=True)
        return False

    def sample(self) -> None:
        now = time.monotonic()
        account_rows: dict[str, dict[str, Any]] = {}
        for account in self.accounts:
            status, ready = http_json(
                self.args.node_url, scoped_path("/readyz", account), 3.0
            )
            _, account_body = http_json(
                self.args.node_url, scoped_path("/account", account), 3.0
            )
            _, positions = http_json(
                self.args.node_url, scoped_path("/positions", account), 3.0
            )
            _, orders = http_json(
                self.args.node_url, scoped_path("/orders", account), 3.0
            )
            td = ready.get("td", {}) if isinstance(ready, dict) else {}
            phase = str(td.get("phase", "unknown"))
            is_ready = bool(ready.get("ready")) if isinstance(ready, dict) else False
            expected = bool(td.get("expected_disconnect"))
            state = self.account_state.setdefault(
                account,
                {
                    "last_ready": None,
                    "phase": "unknown",
                    "down_since": None,
                    "down_expected": False,
                },
            )
            if is_ready:
                if state["last_ready"] is False and state["down_since"] is not None:
                    gap = now - state["down_since"]
                    if state["down_expected"] or state["phase"] in {"closed", "settlement"}:
                        self.expected_gaps += 1
                        self.account_gaps[account]["expected"] += 1
                    else:
                        self.unexpected_gaps += 1
                        self.account_gaps[account]["unexpected"] += 1
                        print(
                            json.dumps(
                                {
                                    "unexpected_gap_s": round(gap, 2),
                                    "phase": state["phase"],
                                    "account": account,
                                }
                            ),
                            flush=True,
                        )
                state["down_since"] = None
                state["down_expected"] = False
            else:
                if state["last_ready"] is True:
                    state["down_since"] = now
                    state["down_expected"] = expected
            state["last_ready"] = is_ready
            state["phase"] = phase
            position_count = (
                len(positions.get("positions", {})) if isinstance(positions, dict) else 0
            )
            order_count = len(orders.get("orders", {})) if isinstance(orders, dict) else 0
            account_rows[account] = {
                "ready_http": status,
                "ready": is_ready,
                "phase": phase,
                "expected_disconnect": expected,
                "md_connected": bool(ready.get("md", {}).get("connected"))
                if isinstance(ready, dict)
                else False,
                "td_connected": bool(td.get("connected")),
                "balance": account_body.get("balance")
                if isinstance(account_body, dict)
                else None,
                "available": account_body.get("available")
                if isinstance(account_body, dict)
                else None,
                "margin": account_body.get("margin")
                if isinstance(account_body, dict)
                else None,
                "position_count": position_count,
                "order_count": order_count,
            }
        primary_name = self.accounts[0]
        primary = account_rows[primary_name]
        all_ready = all(row["ready"] for row in account_rows.values())
        all_expected_when_down = all(
            row["ready"] or row["expected_disconnect"] for row in account_rows.values()
        )
        row = {
            "ts": iso_now(),
            "ready_http": 200 if all_ready else primary["ready_http"],
            "ready": all_ready,
            "phase": primary["phase"] if all_ready else (
                "expected_disconnect" if all_expected_when_down else "disconnected"
            ),
            "expected_disconnect": (not all_ready) and all_expected_when_down,
            "md_connected": all(row["md_connected"] for row in account_rows.values()),
            "td_connected": all(row["td_connected"] for row in account_rows.values()),
            "balance": primary["balance"],
            "available": primary["available"],
            "margin": primary["margin"],
            "position_count": sum(row["position_count"] for row in account_rows.values()),
            "order_count": sum(row["order_count"] for row in account_rows.values()),
            "account": primary_name,
            "accounts": account_rows,
        }
        self.rows.append(row)
        if self.out_file is not None:
            self.out_file.write(json.dumps(row, ensure_ascii=False) + "\n")
            self.out_file.flush()

    def summary(self) -> dict[str, Any]:
        return {
            "started_at": self.args.started_at,
            "finished_at": iso_now(),
            "samples": len(self.rows),
            "accounts": self.accounts,
            "expected_gaps": self.expected_gaps,
            "unexpected_gaps": self.unexpected_gaps,
            "account_gaps": self.account_gaps,
            "rows": str(self.args.out),
            "fatal": self.args.fatal,
        }

    def run(self) -> int:
        self.out_file = self.args.out.open("w", encoding="utf-8")
        if not self.wait_initial():
            self.args.fatal = "initial readiness timeout"
            return 2
        deadline = time.monotonic() + self.args.duration
        next_sample = time.monotonic()
        while not self.stop and time.monotonic() < deadline:
            now = time.monotonic()
            if now < next_sample:
                time.sleep(min(1.0, next_sample - now))
                continue
            self.sample()
            next_sample += self.args.interval
            if len(self.rows) % 20 == 0:
                print(json.dumps(self.rows[-1], ensure_ascii=False), flush=True)
        return 0 if not self.args.fatal else 1


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--node-url", default="http://127.0.0.1:18081")
    parser.add_argument(
        "--accounts",
        default=os.environ.get("TQSDK_SOAK_ACCOUNTS", "default"),
        help="comma separated account ids to sample (first is primary)",
    )
    parser.add_argument("--duration", type=float, default=6 * 3600)
    parser.add_argument("--interval", type=float, default=15.0)
    parser.add_argument("--startup-timeout", type=float, default=90.0)
    parser.add_argument("--out", type=Path, default=Path("artifacts/ctp_session_soak.jsonl"))
    args = parser.parse_args()
    args.started_at = iso_now()
    args.fatal = ""
    return args


def main() -> int:
    args = parse_args()
    args.out.parent.mkdir(parents=True, exist_ok=True)
    runner = Runner(args)
    signal.signal(signal.SIGINT, runner.handle_signal)
    signal.signal(signal.SIGTERM, runner.handle_signal)
    try:
        rc = runner.run()
    finally:
        if runner.out_file is not None:
            runner.out_file.close()
        summary_path = args.out.with_suffix(".summary.json")
        summary_path.write_text(json.dumps(runner.summary(), ensure_ascii=False, indent=2) + "\n")
        print(json.dumps(runner.summary(), ensure_ascii=False, indent=2), flush=True)
    return rc


if __name__ == "__main__":
    raise SystemExit(main())
