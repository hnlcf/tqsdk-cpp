#!/usr/bin/env python3
"""Controlled SimNow/CTP stress probes.

Only run during an open session and with an explicitly allowed SimNow account:

    python3 scripts/ctp_stress_probe.py \
        --node-url http://127.0.0.1:18081 \
        --account sim-test \
        --symbol DCE.v2701 --partial-fill --cancel-race --funds --risk --yes

The probes never intentionally open a position with a marketable order except
the partial-fill case; that case is one-lot-sized beyond visible depth and
reports the resulting position delta.  All non-filled orders use far limits and
are canceled/verified terminal before exit.
"""

from __future__ import annotations

import argparse
import json
import time
import urllib.error
import urllib.request
from typing import Any
from urllib.parse import quote as urlquote, urlparse

PASS = "PASS"
FAIL = "FAIL"
WARN = "WARN"
ACCOUNT = ""


def account_path(path: str) -> str:
    if not ACCOUNT:
        return path
    separator = "&" if "?" in path else "?"
    return f"{path}{separator}account={urlquote(ACCOUNT, safe='')}"


def request(host: str, port: int, method: str, path: str, body: dict[str, Any] | None = None) -> tuple[int, Any]:
    data = None
    headers = {"Accept": "application/json"}
    if body is not None:
        data = json.dumps(body).encode()
        headers["Content-Type"] = "application/json"
    req = urllib.request.Request(
        f"http://{host}:{port}{account_path(path)}",
        data=data,
        headers=headers,
        method=method,
    )
    try:
        with urllib.request.urlopen(req, timeout=10) as response:
            raw = response.read()
            try:
                return response.status, json.loads(raw) if raw else {}
            except json.JSONDecodeError:
                return response.status, {"raw": raw.decode("utf-8", "replace")}
    except urllib.error.HTTPError as exc:
        raw = exc.read()
        try:
            return exc.code, json.loads(raw) if raw else {}
        except json.JSONDecodeError:
            return exc.code, {"raw": raw.decode("utf-8", "replace")}


def quote(host: str, port: int, symbol: str) -> dict[str, Any]:
    status, body = request(host, port, "GET", f"/quote/{symbol}")
    if status != 200 or not isinstance(body, dict):
        raise RuntimeError(f"quote failed: {status} {body}")
    return body


def positions(host: str, port: int, symbol: str) -> dict[str, Any]:
    status, body = request(host, port, "GET", "/positions")
    if status != 200 or not isinstance(body, dict):
        raise RuntimeError(f"positions failed: {status} {body}")
    value = (body.get("positions") or {}).get(symbol)
    return value if isinstance(value, dict) else {}


def wait_order(host: str, port: int, order_id: str, timeout: float) -> dict[str, Any] | None:
    deadline = time.monotonic() + timeout
    last = None
    while time.monotonic() < deadline:
        status, body = request(host, port, "GET", "/orders")
        if status == 200 and isinstance(body, dict):
            order = (body.get("orders") or {}).get(order_id)
            if isinstance(order, dict):
                last = order
                if order.get("is_dead") or order.get("is_error") or str(order.get("status")) == "FINISHED":
                    return order
        time.sleep(0.2)
    return last


def cancel(host: str, port: int, order_id: str) -> dict[str, Any]:
    status, body = request(host, port, "DELETE", f"/order/{order_id}")
    return {"status": status, "body": body}


def submit(host: str, port: int, payload: dict[str, Any]) -> tuple[int, Any]:
    return request(host, port, "POST", "/order", payload)


def far_limit(q: dict[str, Any], direction: str) -> float | None:
    tick = float(q.get("price_tick") or 1)
    if direction == "BUY":
        lower = q.get("lower_limit")
        return float(lower) + tick if lower is not None else None
    upper = q.get("upper_limit")
    return float(upper) - tick if upper is not None else None


def ensure_terminal(host: str, port: int, order_id: str, timeout: float = 15) -> dict[str, Any] | None:
    order = wait_order(host, port, order_id, timeout)
    if order is not None and not (order.get("is_dead") or order.get("is_error") or str(order.get("status")) == "FINISHED"):
        cancel(host, port, order_id)
        order = wait_order(host, port, order_id, 5)
    return order


def partial_fill(host: str, port: int, symbol: str, timeout: float) -> bool:
    q = quote(host, port, symbol)
    bid = q.get("bid_price1")
    ask = q.get("ask_price1")
    bid_depth = int(q.get("bid_volume1") or 0)
    ask_depth = int(q.get("ask_volume1") or 0)
    if bid is None and ask is None:
        print(f"[{FAIL}] partial_fill: no bid/ask")
        return False
    # Sell into the shallower side; this avoids reducing an existing position.
    if bid is not None and (ask is None or bid_depth <= ask_depth):
        direction, price, depth = "SELL", float(bid), bid_depth
    else:
        direction, price, depth = "BUY", float(ask), ask_depth
    # Request well beyond visible depth so a thin book yields a partial fill
    # and leaves a resting remainder that must be canceled.
    volume = max(3, depth * 2 + 1)
    before = int(positions(host, port, symbol).get("volume_long" if direction == "BUY" else "volume_short", 0) or 0)
    payload = {
        "instrument_id": symbol,
        "direction": direction,
        "offset": "OPEN",
        "price_type": "LIMIT",
        "time_cond": "GFD",
        "volume_cond": "ANY",
        "volume": volume,
        "limit_price": price,
    }
    status, response = submit(host, port, payload)
    print(f"[{WARN}] partial_fill submit {status}: {response}")
    if status != 200 or not isinstance(response, dict) or not response.get("success"):
        return False
    order_id = str(response.get("order_id") or "")
    if not order_id:
        return False
    order = wait_order(host, port, order_id, timeout)
    if order is None:
        print(f"[{FAIL}] partial_fill: order not visible")
        return False
    filled = int(order.get("volume_orign", 0) or 0) - int(order.get("volume_left", 0) or 0)
    remaining = int(order.get("volume_left", 0) or 0)
    if remaining > 0:
        cancel(host, port, order_id)
        order = wait_order(host, port, order_id, 5)
    after = int(positions(host, port, symbol).get("volume_long" if direction == "BUY" else "volume_short", 0) or 0)
    ok = filled > 0 and remaining > 0 and after > before
    print(
        f"[{PASS if ok else FAIL}] partial_fill direction={direction} requested={volume} "
        f"filled={filled} remaining={remaining} before={before} after={after} "
        f"last_msg={order.get('last_msg') if order else ''}"
    )
    return ok


def cancel_race(host: str, port: int, symbol: str, iterations: int) -> bool:
    q = quote(host, port, symbol)
    price = far_limit(q, "BUY")
    if price is None:
        print(f"[{FAIL}] cancel_race: no limit price")
        return False
    ok = True
    for i in range(iterations):
        payload = {
            "instrument_id": symbol,
            "direction": "BUY",
            "offset": "OPEN",
            "price_type": "LIMIT",
            "time_cond": "GFD",
            "volume_cond": "ANY",
            "volume": 1,
            "limit_price": price,
        }
        status, response = submit(host, port, payload)
        if status != 200 or not isinstance(response, dict) or not response.get("success"):
            print(f"[{FAIL}] cancel_race place {i}: {status} {response}")
            ok = False
            continue
        order_id = str(response.get("order_id") or "")
        cancel(host, port, order_id)
        order = ensure_terminal(host, port, order_id, 10)
        dead = order is not None and (order.get("is_dead") or order.get("is_error") or str(order.get("status")) == "FINISHED")
        print(f"[{PASS if dead else FAIL}] cancel_race {i}: order={order_id} terminal={dead}")
        ok = ok and dead
    return ok


def funds(host: str, port: int, symbol: str) -> bool:
    q = quote(host, port, symbol)
    price = far_limit(q, "BUY")
    if price is None:
        print(f"[{FAIL}] funds: no limit price")
        return False
    payload = {
        "instrument_id": symbol,
        "direction": "BUY",
        "offset": "OPEN",
        "price_type": "LIMIT",
        "time_cond": "GFD",
        "volume_cond": "ANY",
        "volume": 100_000,
        "limit_price": price,
    }
    status, response = submit(host, port, payload)
    print(f"[{WARN}] funds submit {status}: {response}")
    if status != 200 or not isinstance(response, dict):
        return False
    if not response.get("success"):
        print(f"[{PASS}] funds rejected synchronously: {response.get('error')}")
        return True
    order_id = str(response.get("order_id") or "")
    order = ensure_terminal(host, port, order_id, 15)
    rejected = order is not None and (order.get("is_error") or order.get("is_dead"))
    print(f"[{PASS if rejected else FAIL}] funds terminal={order}")
    return bool(rejected)


def risk(host: str, port: int, symbol: str) -> bool:
    status, response = request(
        host,
        port,
        "POST",
        "/risk/rules",
        {"type": "OPEN_COUNT_LIMIT", "limit": 0, "symbols": [symbol]},
    )
    if status != 200:
        print(f"[{FAIL}] risk add: {status} {response}")
        return False
    q = quote(host, port, symbol)
    price = far_limit(q, "BUY")
    if price is None:
        return False
    status, response = submit(
        host,
        port,
        {
            "instrument_id": symbol,
            "direction": "BUY",
            "offset": "OPEN",
            "price_type": "LIMIT",
            "time_cond": "GFD",
            "volume_cond": "ANY",
            "volume": 1,
            "limit_price": price,
        },
    )
    request(host, port, "DELETE", "/risk/rules")
    ok = status == 200 and isinstance(response, dict) and not response.get("success")
    print(f"[{PASS if ok else FAIL}] risk rejection: {response}")
    return ok


def main() -> int:
    global ACCOUNT
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--node-url", default="http://127.0.0.1:18081")
    parser.add_argument("--account", default="")
    parser.add_argument("--symbol", default="DCE.v2701")
    parser.add_argument("--timeout", type=float, default=10.0)
    parser.add_argument("--partial-fill", action="store_true")
    parser.add_argument("--cancel-race", action="store_true")
    parser.add_argument("--funds", action="store_true")
    parser.add_argument("--risk", action="store_true")
    parser.add_argument("--yes", action="store_true")
    args = parser.parse_args()
    if not args.yes:
        raise SystemExit("refusing stress probes without --yes")
    ACCOUNT = args.account.strip()
    parsed = urlparse(args.node_url)
    if parsed.hostname is None or parsed.port is None:
        raise SystemExit("invalid node URL")
    host, port = parsed.hostname, parsed.port
    status, ready = request(host, port, "GET", "/readyz")
    td = ready.get("td", {}) if isinstance(ready, dict) else {}
    phase = str(td.get("phase", ""))
    if (
        status != 200
        or not isinstance(ready, dict)
        or ready.get("closed")
        or not td.get("ready")
        or phase not in ("open", "ready")
    ):
        raise SystemExit(f"stress probes require an open trading session: {status} {ready}")

    ok = True
    if args.partial_fill:
        ok = partial_fill(host, port, args.symbol, args.timeout) and ok
    if args.cancel_race:
        ok = cancel_race(host, port, args.symbol, 5) and ok
    if args.funds:
        ok = funds(host, port, args.symbol) and ok
    if args.risk:
        ok = risk(host, port, args.symbol) and ok
    return 0 if ok else 1


if __name__ == "__main__":
    raise SystemExit(main())
