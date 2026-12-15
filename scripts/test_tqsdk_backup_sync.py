#!/usr/bin/env python3
"""Unit tests for scripts/tqsdk_backup_sync.py."""

from __future__ import annotations

import json
import shutil
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path

SCRIPT = Path(__file__).with_name("tqsdk_backup_sync.py")


def run_sync(*args: str) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        [sys.executable, str(SCRIPT), *args],
        capture_output=True,
        text=True,
    )


def make_backup(path: Path, payload: bytes = b"parquet-data") -> Path:
    path.mkdir(parents=True, exist_ok=True)
    (path / "schema.sql").write_text("CREATE TABLE t(i INT);\n", encoding="utf-8")
    (path / "load.sql").write_text("COPY t FROM 't.parquet';\n", encoding="utf-8")
    (path / "t.parquet").write_bytes(payload)
    return path


class BackupSyncTests(unittest.TestCase):
    def test_manifest_creation_verification_and_corruption_detection(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            home = Path(tmp)
            backup = make_backup(home / "archive" / "backups" / "backup_1")
            created = run_sync("--home", str(home))
            self.assertEqual(created.returncode, 0, created.stderr)
            payload = json.loads(created.stdout)
            self.assertTrue(payload["ok"])
            self.assertTrue(payload["manifest"]["created"])
            manifest = backup / "SHA256SUMS"
            self.assertTrue(manifest.is_file())
            self.assertIn("t.parquet", manifest.read_text(encoding="utf-8"))

            verified = run_sync("--home", str(home), "--verify-only")
            self.assertEqual(verified.returncode, 0, verified.stdout)
            self.assertTrue(json.loads(verified.stdout)["manifest"]["verified"])

            (backup / "t.parquet").write_bytes(b"corrupted")
            corrupted = run_sync("--home", str(home), "--verify-only")
            self.assertNotEqual(corrupted.returncode, 0)
            self.assertIn("checksum mismatch", corrupted.stdout)

    def test_offsite_copy_verifies_and_retains_newest(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            home = Path(tmp) / "home"
            offsite = Path(tmp) / "offsite"
            backups = home / "archive" / "backups"
            for index in range(1, 4):
                backup = make_backup(backups / f"backup_{index}", f"data-{index}".encode())
                timestamp = time.time() - (10 - index) * 60
                for path in [backup, backup / "t.parquet"]:
                    import os

                    os.utime(path, (timestamp, timestamp))
                result = run_sync(
                    "--home",
                    str(home),
                    "--offsite-dir",
                    str(offsite),
                    "--offsite-keep",
                    "2",
                )
                self.assertEqual(result.returncode, 0, result.stdout)
            copied = offsite / "backup_3"
            self.assertTrue((copied / "SHA256SUMS").is_file())
            self.assertTrue((copied / "t.parquet").is_file())
            current = run_sync("--home", str(home), "--offsite-dir", str(offsite), "--offsite-keep", "2")
            self.assertEqual(current.returncode, 0, current.stdout)
            payload = json.loads(current.stdout)
            self.assertTrue(payload["offsite"]["verified"])
            self.assertTrue((offsite / "backup_3").exists())
            self.assertTrue((offsite / "backup_2").exists())
            self.assertFalse((offsite / "backup_1").exists())

    def test_rclone_remote_can_target_local_directory(self) -> None:
        if not shutil.which("rclone"):
            self.skipTest("rclone not installed")
        with tempfile.TemporaryDirectory() as tmp:
            home = Path(tmp) / "home"
            remote = Path(tmp) / "rclone-target"
            make_backup(home / "archive" / "backups" / "backup_42")
            result = run_sync(
                "--home",
                str(home),
                "--rclone-remote",
                str(remote),
            )
            self.assertEqual(result.returncode, 0, result.stdout)
            payload = json.loads(result.stdout)
            self.assertTrue(payload["rclone"]["verified"])
            self.assertTrue((remote / "backup_42" / "t.parquet").is_file())
            self.assertTrue((remote / "backup_42" / "SHA256SUMS").is_file())


if __name__ == "__main__":
    unittest.main()
