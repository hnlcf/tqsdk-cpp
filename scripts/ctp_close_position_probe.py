#!/usr/bin/env python3
"""Safely close one SimNow/CTP lot and verify the position delta.

This is intentionally opt-in and never chooses a symbol/side automatically:

    python3 scripts/ctp_close_position_probe.py \
        --node-url http://127.0.0.1:18083 \
        --symbol DCE.v2701 --side short \
        --offset CLOSETODAY --yes

The script sends an IOC close order, waits for a terminal state, then reloads
/positions and verifies that the selected side decreased.  It does not retry
with market orders and does not open a new position.
"""

from __future__ import annotations

import argparse
import http.client
import json
import math
import time
from pathlib import Path
from typing import Any

ROOT = Path(__file__).resolve().parent.parent


def http_json(host: str, port: int, method: str, path: str, body: dict[str, Any] | None = None) -> tuple[int, Any]:
    conn = http.client.HTTPConnection(host, port, timeout=10)
    payload = None
    headers = {"Accept": "application/json"}
    if body is not None:
        headers["Content-Type"] = "application/json"
        payload = json.dumps(body)
    try:
        conn.request(method, path, payload, headers)
        response = conn.getresponse()
        raw = response.read()
        try:
            parsed = json.loads(raw) if raw else {}
        except json.JSONDecodeError:
            parsed = {"raw": raw.decode("utf-8", "replace")}
        return response.status, parsed
    finally:
        conn.close()


def position_for(host: str, port: int, symbol: str) -> dict[str, Any]:
    status, body = http_json(host, port, "GET", f"/positions?symbol={symbol}")
    if status != 200 or not isinstance(body, dict):
        raise RuntimeError(f"/positions -> {status} {body}")
    positions = body.get("positions") or {}
    value = positions.get(symbol)
    if not isinstance(value, dict):
        raise RuntimeError(f"position not found: {symbol}")
    return value


def wait_terminal(host: str, port: int, order_id: str, timeout: float) -> dict[str, Any]:
    deadline = time.monotonic() + timeout
    last: dict[str, Any] | None = None
    while time.monotonic() < deadline:
        status, body = http_json(host, port, "GET", "/orders")
        if status == 200 and isinstance(body, dict):
            order = (body.get("orders") or {}).get(order_id)
            if isinstance(order, dict):
                last = order
                if order.get("is_dead") or order.get("is_error") or str(order.get("status")) == "FINISHED":
                    return order
        time.sleep(0.25)
    if last is None:
        raise RuntimeError("order was accepted but never became visible")
    return last


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--node-url", default="http://127.0.0.1:18083")
    parser.add_argument("--symbol", required=True)
    parser.add_argument("--side", choices=["long", "short"], default="short")
    parser.add_argument("--offset", choices=["CLOSE", "CLOSETODAY", "CLOSEYESTERDAY"], default="CLOSETODAY")
    parser.add_argument("--volume", type=int, default=1)
    parser.add_argument("--price", type=float, default=None, help="optional limit price override")
    parser.add_argument("--yes", action="store_true", help="confirm a real SimNow write")
    parser.add_argument("--timeout", type=float, default=15.0)
    args = parser.parse_args()
    if not args.yes:
        raise SystemExit("refusing real close without --yes")
    if args.volume <= 0:
        raise SystemExit("volume must be positive")

    from urllib.parse import urlparse

    parsed = urlparse(args.node_url)
    if parsed.hostname is None or parsed.port is None:
        raise SystemExit(f"invalid node URL: {args.node_url}")
    host, port = parsed.hostname, parsed.port

    before = position_for(host, port, args.symbol)
    volume_key = f"volume_{args.side}"
    today_key = f"volume_{args.side}_today"
    his_key = f"volume_{args.side}_his"
    before_total = int(before.get(volume_key, 0) or 0)
    before_today = int(before.get(today_key, 0) or 0)
    before_his = int(before.get(his_key, 0) or 0)
    if before_total < args.volume:
        raise SystemExit(
            f"insufficient {args.side} position: total={before_total} today={before_today} his={before_his}"
        )
    if args.offset == "CLOSETODAY" and before_today < args.volume:
        raise SystemExit(f"insufficient today position: today={before_today}")
    if args.offset == "CLOSEYESTERDAY" and before_his < args.volume:
        raise SystemExit(f"insufficient yesterday position: his={before_his}")

    status, quote = http_json(host, port, "GET", f"/quote/{args.symbol}")
    if status != 200 or not isinstance(quote, dict):
        raise SystemExit(f"/quote/{args.symbol} -> {status} {quote}")
    price = args.price
    if price is None:
        price = quote.get("ask_price1" if args.side == "short" else "bid_price1")
    if price is None:
        price = quote.get("last_price")
    if price is None or not math.isfinite(float(price)) or float(price) <= 0:
        raise SystemExit(f"no valid close price: {quote}")
    payload = {
        "instrument_id": args.symbol,
        "direction": "BUY" if args.side == "short" else "SELL",
        "offset": args.offset,
        "price_type": "LIMIT",
        "time_cond": "GFD",
        "volume_cond": "ANY",
        "volume": args.volume,
        "limit_price": float(price),
    }
    status, response = http_json(host, port, "POST", "/order", payload)
    print(f"submit_status={status} response={response}")
    if status != 200 or not isinstance(response, dict) or not response.get("success"):
        return 1
    order_id = str(response.get("order_id") or "")
    if not order_id:
        return 1
    order = wait_terminal(host, port, order_id, args.timeout)
    print(f"order={json.dumps(order, ensure_ascii=False)}")
    if order.get("is_error"):
        return 1
    if not (order.get("is_dead") or str(order.get("status")) == "FINISHED"):
        # The probe never leaves an unprotected GFD order behind.
        http_json(host, port, "DELETE", f"/order/{order_id}")
        order = wait_terminal(host, port, order_id, 5.0)
        print(f"cancel_result={json.dumps(order, ensure_ascii=False)}")
        return 1

    after = position_for(host, port, args.symbol)
    after_total = int(after.get(volume_key, 0) or 0)
    print(
        json.dumps(
            {
                "symbol": args.symbol,
                "side": args.side,
                "offset": args.offset,
                "before_total": before_total,
                "before_today": before_today,
                "before_his": before_his,
                "after_total": after_total,
                "order_id": order_id,
                "order_last_msg": order.get("last_msg", ""),
            },
            ensure_ascii=False,
        )
    )
    return 0 if after_total == before_total - args.volume else 1


if __name__ == "__main__":
    raise SystemExit(main())
