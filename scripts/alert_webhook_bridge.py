#!/usr/bin/env python3
"""Local Alertmanager webhook receiver that records notifications to JSONL.

Alertmanager sends v2 webhook payloads to `/alerts`; each alert is appended to
`<home>/logs/alertmanager_alerts.jsonl` (0600) so webhook delivery, escalation
and resolution are auditable even without an external chat/email webhook.
Optional external webhook receivers can be configured alongside this one via
`TQSDK_ALERT_WEBHOOK_URL` in scripts/deploy_monitoring.sh.
"""

from __future__ import annotations

import argparse
import fcntl
import json
import os
import signal
import threading
import time
from datetime import datetime
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any

MAX_BODY_BYTES = 2 * 1024 * 1024


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--home",
        default=os.environ.get("TQSDK_HOME", "/home/hnlcf/Applications/tqsdk"),
    )
    parser.add_argument("--bind", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=9094)
    parser.add_argument("--path", default="/alerts")
    parser.add_argument("--log-file", default="")
    return parser.parse_args()


def iso_now() -> str:
    return datetime.now().astimezone().isoformat(timespec="seconds")


def parse_alertmanager_payload(payload: Any) -> list[dict[str, Any]]:
    if not isinstance(payload, dict):
        raise ValueError("webhook payload must be a JSON object")
    alerts = payload.get("alerts")
    if not isinstance(alerts, list):
        raise ValueError("webhook payload is missing alerts array")
    receiver = str(payload.get("receiver") or "")
    group_status = str(payload.get("status") or "")
    group_key = str(payload.get("groupKey") or "")
    records: list[dict[str, Any]] = []
    received = iso_now()
    for alert in alerts:
        if not isinstance(alert, dict):
            continue
        labels = alert.get("labels")
        if not isinstance(labels, dict):
            labels = {}
        annotations = alert.get("annotations")
        if not isinstance(annotations, dict):
            annotations = {}
        labels = {str(key): str(value) for key, value in labels.items()}
        annotations = {str(key): str(value) for key, value in annotations.items()}
        records.append(
            {
                "ts": received,
                "source": "alertmanager",
                "receiver": receiver,
                "group_key": group_key,
                "group_status": group_status,
                "status": str(alert.get("status") or group_status),
                "alertname": labels.get("alertname", ""),
                "severity": labels.get("severity", "warning"),
                "fingerprint": str(alert.get("fingerprint") or ""),
                "labels": labels,
                "annotations": annotations,
                "starts_at": str(alert.get("startsAt") or ""),
                "ends_at": str(alert.get("endsAt") or ""),
                "generator_url": str(alert.get("generatorURL") or ""),
            }
        )
    return records


def append_jsonl(path: Path, records: list[dict[str, Any]]) -> None:
    if not records:
        return
    path.parent.mkdir(parents=True, exist_ok=True)
    lock_path = path.parent / f".{path.name}.lock"
    with lock_path.open("a", encoding="utf-8") as lock_handle:
        os.chmod(lock_path, 0o600)
        fcntl.flock(lock_handle.fileno(), fcntl.LOCK_EX)
        try:
            with path.open("a", encoding="utf-8") as handle:
                os.chmod(path, 0o600)
                for record in records:
                    handle.write(json.dumps(record, ensure_ascii=False) + "\n")
                handle.flush()
                os.fsync(handle.fileno())
        finally:
            fcntl.flock(lock_handle.fileno(), fcntl.LOCK_UN)


def make_handler(path: str, log_path: Path):
    class Handler(BaseHTTPRequestHandler):
        server_version = "tqsdk-alert-webhook/1"

        def log_message(self, format: str, *args: Any) -> None:
            print(
                json.dumps(
                    {
                        "ts": iso_now(),
                        "source": "alert_webhook",
                        "message": format % args,
                    },
                    ensure_ascii=False,
                ),
                flush=True,
            )

        def send_json(self, status: int, body: dict[str, Any]) -> None:
            encoded = json.dumps(body, ensure_ascii=False).encode("utf-8")
            self.send_response(status)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(encoded)))
            self.end_headers()
            self.wfile.write(encoded)

        def do_GET(self) -> None:  # noqa: N802 - BaseHTTPRequestHandler API
            if self.path.split("?", 1)[0] == "/healthz":
                self.send_json(
                    200,
                    {
                        "ok": True,
                        "service": "tqsdk-alert-webhook",
                        "log_file": str(log_path),
                    },
                )
                return
            self.send_json(404, {"ok": False, "error": "not found"})

        def do_POST(self) -> None:  # noqa: N802 - BaseHTTPRequestHandler API
            if self.path.split("?", 1)[0] != path:
                self.send_json(404, {"ok": False, "error": "not found"})
                return
            try:
                length = int(self.headers.get("Content-Length", "0"))
            except ValueError:
                length = 0
            if length <= 0 or length > MAX_BODY_BYTES:
                self.send_json(400, {"ok": False, "error": "invalid content length"})
                return
            raw = self.rfile.read(length)
            try:
                payload = json.loads(raw.decode("utf-8"))
                records = parse_alertmanager_payload(payload)
                append_jsonl(log_path, records)
            except Exception as error:  # keep Alertmanager informed with 400
                self.send_json(400, {"ok": False, "error": str(error)})
                return
            self.send_json(200, {"ok": True, "received": len(records)})

    return Handler


def main() -> int:
    args = parse_args()
    home = Path(args.home).expanduser().resolve()
    log_path = (
        Path(args.log_file).expanduser().resolve()
        if args.log_file
        else home / "logs" / "alertmanager_alerts.jsonl"
    )
    server = ThreadingHTTPServer(
        (args.bind, args.port), make_handler(args.path, log_path)
    )
    server.daemon_threads = True

    def stop(_signum: int, _frame: Any) -> None:
        threading.Thread(target=server.shutdown, daemon=True).start()

    signal.signal(signal.SIGTERM, stop)
    signal.signal(signal.SIGINT, stop)
    print(
        json.dumps(
            {
                "ts": iso_now(),
                "service": "tqsdk-alert-webhook",
                "bind": f"{args.bind}:{args.port}",
                "path": args.path,
                "log_file": str(log_path),
            },
            ensure_ascii=False,
        ),
        flush=True,
    )
    try:
        server.serve_forever(poll_interval=0.5)
    finally:
        server.server_close()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
