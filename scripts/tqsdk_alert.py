#!/usr/bin/env python3
"""Record a local alert and optionally forward it to a webhook.

Alerts are appended as JSON lines to $TQSDK_HOME/logs/alerts.jsonl. If
TQSDK_ALERT_WEBHOOK_URL is set, the same payload is POSTed as JSON with a short
timeout; webhook failures never fail the caller.
"""

from __future__ import annotations

import argparse
import json
import os
import sys
import urllib.request
from datetime import datetime, timezone
from pathlib import Path


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--home",
        default=os.environ.get("TQSDK_HOME", "/home/hnlcf/Applications/tqsdk"),
    )
    parser.add_argument("--source", required=True)
    parser.add_argument("--severity", default="error")
    parser.add_argument("--message", required=True)
    parser.add_argument("--details", default="", help="optional JSON details")
    parser.add_argument("--webhook", default=os.environ.get("TQSDK_ALERT_WEBHOOK_URL", ""))
    args = parser.parse_args()

    details = None
    if args.details:
        try:
            details = json.loads(args.details)
        except json.JSONDecodeError:
            details = {"raw": args.details}
    entry = {
        "ts": datetime.now(timezone.utc).astimezone().isoformat(timespec="seconds"),
        "severity": args.severity,
        "source": args.source,
        "message": args.message,
        "details": details,
    }
    log_dir = Path(args.home) / "logs"
    log_dir.mkdir(parents=True, exist_ok=True)
    alert_file = log_dir / "alerts.jsonl"
    with alert_file.open("a", encoding="utf-8") as handle:
        handle.write(json.dumps(entry, ensure_ascii=False) + "\n")
    if args.webhook:
        try:
            request = urllib.request.Request(
                args.webhook,
                data=json.dumps(entry, ensure_ascii=False).encode("utf-8"),
                headers={"Content-Type": "application/json"},
                method="POST",
            )
            with urllib.request.urlopen(request, timeout=5):
                pass
        except Exception as error:  # noqa: BLE001 - alerting must not fail callers
            print(f"alert webhook failed: {error}", file=sys.stderr)
    print(json.dumps(entry, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
