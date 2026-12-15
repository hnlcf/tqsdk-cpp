#!/usr/bin/env python3
"""Unit tests for scripts/alert_webhook_bridge.py."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
import alert_webhook_bridge as bridge  # noqa: E402


class AlertWebhookTests(unittest.TestCase):
    def test_parse_alertmanager_payload(self) -> None:
        records = bridge.parse_alertmanager_payload(
            {
                "receiver": "tqsdk-default",
                "status": "firing",
                "groupKey": "{}:{alertname=\"TqSdkNodeDown\"}",
                "alerts": [
                    {
                        "status": "firing",
                        "labels": {
                            "alertname": "TqSdkNodeDown",
                            "severity": "critical",
                            "account": "default",
                        },
                        "annotations": {"summary": "node down"},
                        "startsAt": "2026-12-15T12:00:00Z",
                        "endsAt": "0001-01-01T00:00:00Z",
                        "fingerprint": "abc123",
                        "generatorURL": "http://127.0.0.1:9090/graph",
                    }
                ],
            }
        )
        self.assertEqual(len(records), 1)
        record = records[0]
        self.assertEqual(record["alertname"], "TqSdkNodeDown")
        self.assertEqual(record["severity"], "critical")
        self.assertEqual(record["labels"]["account"], "default")
        self.assertEqual(record["annotations"]["summary"], "node down")
        self.assertEqual(record["receiver"], "tqsdk-default")
        self.assertEqual(record["status"], "firing")

    def test_parse_rejects_missing_alerts(self) -> None:
        with self.assertRaises(ValueError):
            bridge.parse_alertmanager_payload({"status": "firing"})

    def test_append_jsonl_is_one_line_per_alert(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "logs" / "alertmanager_alerts.jsonl"
            bridge.append_jsonl(
                path,
                [
                    {"alertname": "A", "status": "firing"},
                    {"alertname": "B", "status": "resolved"},
                ],
            )
            lines = path.read_text(encoding="utf-8").splitlines()
            self.assertEqual([json.loads(line)["alertname"] for line in lines], ["A", "B"])
            self.assertEqual(path.stat().st_mode & 0o777, 0o600)


if __name__ == "__main__":
    unittest.main()
