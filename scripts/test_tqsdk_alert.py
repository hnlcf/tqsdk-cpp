#!/usr/bin/env python3
"""Unit tests for scripts/tqsdk_alert.py (stdlib unittest, no network)."""

from __future__ import annotations

import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

SCRIPT = Path(__file__).with_name("tqsdk_alert.py")


def run_alert(home: Path, *args: str, env_extra: dict[str, str] | None = None) -> dict:
    env = os.environ.copy()
    env.update(
        {
            "TQSDK_ALERT_DEDUP_WINDOW": "300",
            "TQSDK_ALERT_ESCALATE_AFTER": "2",
            "TQSDK_ALERT_WEBHOOK_URL": "",
        }
    )
    if env_extra:
        env.update(env_extra)
    proc = subprocess.run(
        [sys.executable, str(SCRIPT), "--home", str(home), *args],
        capture_output=True,
        text=True,
        env=env,
        check=True,
    )
    return json.loads(proc.stdout)


class AlertScriptTests(unittest.TestCase):
    def test_dedup_escalation_recovery_and_silence(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            home = Path(tmp)
            first = run_alert(
                home,
                "--source",
                "node",
                "--severity",
                "error",
                "--message",
                "node is not ready",
                "--details",
                '{"ready":false}',
            )
            self.assertEqual(first["severity"], "error")
            self.assertFalse(first["escalated"])

            second = run_alert(
                home,
                "--source",
                "node",
                "--severity",
                "error",
                "--message",
                "node is not ready",
            )
            self.assertEqual(second["suppressed"], "dedup")
            self.assertEqual(second["repeat_count"], 2)

            third = run_alert(
                home,
                "--source",
                "node",
                "--severity",
                "error",
                "--message",
                "node is not ready",
            )
            self.assertEqual(third["severity"], "critical")
            self.assertTrue(third["escalated"])
            self.assertIn("escalated x3", third["message"])

            recovered = run_alert(
                home,
                "--source",
                "node",
                "--severity",
                "info",
                "--message",
                "node recovered",
            )
            self.assertEqual(recovered["severity"], "info")
            after_recovery = run_alert(
                home,
                "--source",
                "node",
                "--severity",
                "error",
                "--message",
                "node is not ready",
            )
            self.assertEqual(after_recovery["severity"], "error")
            self.assertEqual(after_recovery["repeat_count"], 1)

            silence = run_alert(
                home,
                "--action",
                "silence",
                "--source",
                "node",
                "--message",
                "ignored",
                "--match",
                "not ready",
                "--silence-minutes",
                "5",
                "--reason",
                "maintenance",
            )
            self.assertEqual(silence["source"], "node")
            suppressed = run_alert(
                home,
                "--source",
                "node",
                "--severity",
                "error",
                "--message",
                "node is not ready",
            )
            self.assertEqual(suppressed["suppressed"], "silence")
            silences = run_alert(home, "--action", "list-silences")
            self.assertEqual(len(silences), 1)

            alert_file = home / "logs" / "alerts.jsonl"
            lines = [
                json.loads(line)
                for line in alert_file.read_text(encoding="utf-8").splitlines()
                if line.strip()
            ]
            self.assertEqual(len(lines), 4)
            self.assertEqual(os.stat(alert_file).st_mode & 0o777, 0o600)
            state = json.loads((home / "logs" / "alert_state.json").read_text())
            self.assertIn("node:node is not ready", state)

    def test_webhook_payload_and_token(self) -> None:
        import http.server
        import threading

        received: list[dict] = []

        class Handler(http.server.BaseHTTPRequestHandler):
            def do_POST(self) -> None:  # noqa: N802
                length = int(self.headers.get("Content-Length", "0"))
                received.append(
                    {
                        "auth": self.headers.get("Authorization"),
                        "body": json.loads(self.rfile.read(length)),
                    }
                )
                self.send_response(200)
                self.end_headers()

            def log_message(self, *_args) -> None:
                return

        server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            with tempfile.TemporaryDirectory() as tmp:
                url = f"http://127.0.0.1:{server.server_address[1]}/hook"
                result = run_alert(
                    Path(tmp),
                    "--source",
                    "archive",
                    "--message",
                    "archive health check failed",
                    env_extra={
                        "TQSDK_ALERT_WEBHOOK_URL": url,
                        "TQSDK_ALERT_WEBHOOK_TOKEN": "hook-secret",
                    },
                )
                self.assertEqual(result["source"], "archive")
            self.assertEqual(len(received), 1)
            self.assertEqual(received[0]["auth"], "Bearer hook-secret")
            self.assertEqual(received[0]["body"]["source"], "archive")
        finally:
            server.shutdown()
            server.server_close()


if __name__ == "__main__":
    unittest.main()
