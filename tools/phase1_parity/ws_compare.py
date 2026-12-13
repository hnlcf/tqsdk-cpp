"""Compare the read-only Phase 1 WS snapshot between the C++ and Rust nodes."""

import asyncio
import difflib
import json
import sys

import websockets


SYMBOL = "SHFE.rb2701"
TOPICS = ["account", "orders", "trades", "positions"]


def normalize(value):
    if isinstance(value, dict):
        out = {
            key: normalize(item)
            for key, item in value.items()
            if key != "timestamp_ns"
        }
        # C++ diff merge ignores null price patches, so a flat position keeps
        # stale open/position prices while the C++ fixture gateway exposes the
        # semantic value (unknown when volume is zero). Normalize only those
        # presentation-only fields for cross-gateway comparison.
        if out.get("volume_long") == 0 and out.get("volume_short") == 0:
            for key in (
                "open_price_long",
                "open_price_short",
                "position_price_long",
                "position_price_short",
            ):
                if key in out:
                    out[key] = None
        return out
    if isinstance(value, list):
        items = [normalize(item) for item in value]
        items.sort(key=lambda item: json.dumps(item, sort_keys=True))
        return items
    return value


async def snapshot(port):
    uri = f"ws://127.0.0.1:{port}/stream"
    async with websockets.connect(uri) as socket:
        welcome = json.loads(await asyncio.wait_for(socket.recv(), 5))
        await socket.send(
            json.dumps(
                {
                    "op": "subscribe",
                    "symbols": [SYMBOL],
                    "topics": TOPICS,
                }
            )
        )
        subscribed = json.loads(await asyncio.wait_for(socket.recv(), 5))
        snapshot_message = json.loads(await asyncio.wait_for(socket.recv(), 5))
        return {
            "welcome": welcome,
            "subscribed": subscribed,
            "snapshot": snapshot_message,
        }


async def main():
    if len(sys.argv) != 4:
        print("usage: ws_compare.py CPP_PORT RUST_PORT OUTPUT_JSON", file=sys.stderr)
        return 2
    cpp_port, rust_port, output = int(sys.argv[1]), int(sys.argv[2]), sys.argv[3]
    cpp = normalize(await snapshot(cpp_port))
    rust = normalize(await snapshot(rust_port))
    with open(output, "w", encoding="utf-8") as handle:
        json.dump({"cpp": cpp, "rust": rust}, handle, sort_keys=True, indent=2)
    if cpp == rust:
        return 0
    cpp_text = json.dumps(cpp, sort_keys=True, indent=2).splitlines()
    rust_text = json.dumps(rust, sort_keys=True, indent=2).splitlines()
    print(
        "\n".join(
            difflib.unified_diff(
                cpp_text,
                rust_text,
                fromfile="cpp-ws",
                tofile="rust-ws",
                lineterm="",
            )
        ),
        file=sys.stderr,
    )
    return 1


if __name__ == "__main__":
    raise SystemExit(asyncio.run(main()))
