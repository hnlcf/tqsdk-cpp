#!/usr/bin/env python3
"""Unit tests for scripts/tqsdk_retention.py."""

from __future__ import annotations

import json
import os
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path

SCRIPT = Path(__file__).with_name("tqsdk_retention.py")


def age(path: Path, days: float) -> None:
    date = time.time() - days * 86400.0
    os.utime(path, (date, date))


class RetentionTests(unittest.TestCase):
    def test_dry_run_and_real_prune(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            home = Path(tmp)
            old_soak = home / "logs" / "live_soak" / "ctp_session_old.jsonl"
            new_soak = home / "logs" / "live_soak" / "ctp_session_new.jsonl"
            old_smoke = home / "logs" / "manager_local_smoke" / "manager_local_smoke_old.md"
            old_infra = home / "logs" / "live_infra" / "infra_20260101.jsonl"
            old_agent_log = home / "run" / "agent" / "logs" / "sim-dynamic-1-td.log"
            alerts = home / "logs" / "alerts.jsonl"
            for path in [old_soak, new_soak, old_smoke, old_infra, old_agent_log, alerts]:
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text("data\n", encoding="utf-8")
            for path in [old_soak, old_smoke, old_infra, old_agent_log]:
                age(path, 60)
            alerts.write_text("x" * 2048, encoding="utf-8")

            backups = home / "archive" / "backups"
            for index in range(1, 11):
                path = backups / f"backup_{index:04d}"
                path.mkdir(parents=True)
                age(path, 100 - index)

            old_tick = home / "archive" / "ticks" / "exchange=SHFE" / "year=2025" / "month=01" / "part-old.parquet"
            new_tick = home / "archive" / "ticks" / "exchange=SHFE" / "year=2026" / "month=12" / "part-new.parquet"
            for path in [old_tick, new_tick]:
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(b"parquet")
            age(old_tick, 90)

            base_cmd = [
                sys.executable,
                str(SCRIPT),
                "--home",
                str(home),
                "--logs-days",
                "30",
                "--smoke-days",
                "30",
                "--backup-days",
                "20",
                "--backup-keep",
                "3",
                "--alerts-max-bytes",
                "1024",
                "--tick-days",
                "30",
                "--min-free-gb",
                "0",
            ]
            dry = subprocess.run(
                [*base_cmd, "--dry-run"], capture_output=True, text=True, check=True
            )
            dry_result = json.loads(dry.stdout)
            self.assertTrue(dry_result["dry_run"])
            self.assertTrue(old_soak.exists())
            self.assertEqual(len(dry_result["removed_backups"]), 7)
            self.assertIsNotNone(dry_result["rotated_alerts"])
            self.assertEqual(dry_result["removed_tick_files"], 1)
            self.assertGreater(dry_result["reclaimed_tick_bytes"], 0)
            self.assertTrue(old_tick.exists())
            self.assertGreater(dry_result["disk"]["total_bytes"], 0)

            real = subprocess.run(base_cmd, capture_output=True, text=True, check=True)
            result = json.loads(real.stdout)
            self.assertTrue(result["ok"], result)
            self.assertFalse(old_soak.exists())
            self.assertTrue(new_soak.exists())
            self.assertFalse(old_smoke.exists())
            self.assertFalse(old_infra.exists())
            self.assertFalse(old_agent_log.exists())
            self.assertFalse(alerts.exists())
            archived = list((home / "logs" / "archive").glob("alerts-*.jsonl"))
            self.assertEqual(len(archived), 1)
            remaining = sorted(path.name for path in backups.iterdir())
            self.assertEqual(remaining, ["backup_0008", "backup_0009", "backup_0010"])
            self.assertFalse(old_tick.exists())
            self.assertTrue(new_tick.exists())
            self.assertFalse(old_tick.parent.parent.exists())
            self.assertEqual(result["removed_tick_files"], 1)

    def test_tick_capacity_prunes_oldest_and_keeps_newest(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            home = Path(tmp)
            tick_dir = home / "archive" / "ticks" / "exchange=SHFE" / "year=2026" / "month=12"
            tick_dir.mkdir(parents=True)
            files = []
            for index, days in enumerate((30, 20, 10)):
                path = tick_dir / f"part-{index}.parquet"
                path.write_bytes(b"x" * 1024)
                age(path, days)
                files.append(path)

            cmd = [
                sys.executable,
                str(SCRIPT),
                "--home",
                str(home),
                "--logs-days",
                "30",
                "--backup-days",
                "30",
                "--tick-days",
                "90",
                "--tick-max-gb",
                "0.000002",  # 2147 bytes > 2048 after one removal, < 3072 initially
                "--min-free-gb",
                "0",
            ]
            dry = subprocess.run([*cmd, "--dry-run"], capture_output=True, text=True, check=True)
            dry_result = json.loads(dry.stdout)
            self.assertEqual(dry_result["removed_tick_capacity_files"], 1)
            self.assertEqual(dry_result["reclaimed_tick_capacity_bytes"], 1024)
            self.assertTrue(files[0].exists())

            real = subprocess.run(cmd, capture_output=True, text=True, check=True)
            result = json.loads(real.stdout)
            self.assertTrue(result["ok"], result)
            self.assertEqual(result["removed_tick_capacity_files"], 1)
            self.assertFalse(files[0].exists())
            self.assertTrue(files[1].exists())
            self.assertTrue(files[2].exists())


if __name__ == "__main__":
    unittest.main()
