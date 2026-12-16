#!/usr/bin/env python3
"""Unit tests for scripts/ops_exporter.py."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
import ops_exporter  # noqa: E402


def make_backup(path: Path, with_manifest: bool = True) -> None:
    path.mkdir(parents=True, exist_ok=True)
    (path / "schema.sql").write_text("-- schema\n", encoding="utf-8")
    (path / "load.sql").write_text("-- load\n", encoding="utf-8")
    (path / "kline_bars.parquet").write_bytes(b"x" * 128)
    if with_manifest:
        (path / "SHA256SUMS").write_text(
            ("a" * 64) + "  schema.sql\n" + ("b" * 64) + "  kline_bars.parquet\n",
            encoding="utf-8",
        )


class OpsExporterTests(unittest.TestCase):
    def test_metrics_include_disk_backup_and_offsite(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            home = Path(tmp) / "home"
            offsite = Path(tmp) / "offsite"
            (home / "archive" / "ticks" / "exchange=SHFE").mkdir(parents=True)
            (home / "archive" / "ticks" / "exchange=SHFE" / "part-1.parquet").write_bytes(
                b"tick"
            )
            (home / "archive" / "archive.duckdb").write_bytes(b"db" * 10)
            make_backup(home / "archive" / "backups" / "backup_1797315490981")
            make_backup(offsite / "backup_1797315490981")
            (home / "config").mkdir(parents=True)
            (home / "config" / "backup.env").write_text(
                f"TQSDK_BACKUP_OFFSITE_DIR={offsite}\n", encoding="utf-8"
            )
            compact = home / "logs" / "archive_compact" / "last-run.json"
            compact.parent.mkdir(parents=True)
            compact.write_text(
                json.dumps({"ok": True, "job_id": "job-1", "state": "done"}),
                encoding="utf-8",
            )
            update = home / "logs" / "archive_update" / "last-run.json"
            update.parent.mkdir(parents=True)
            update.write_text(
                json.dumps({"ok": True, "update": {"id": "job-2"}}),
                encoding="utf-8",
            )
            (home / "config" / "singbox-pool.json").write_text(
                json.dumps(
                    {
                        "inbounds": [
                            {"type": "mixed", "listen_port": 65101},
                            {"type": "mixed", "listen_port": 65102},
                        ],
                        "outbounds": [
                            {"type": "anytls", "tag": "node-01"},
                            {"type": "anytls", "tag": "node-02"},
                        ],
                    }
                ),
                encoding="utf-8",
            )
            collector = ops_exporter.Collector(home)
            text = collector.metrics_text()
            self.assertIn("tqsdk_ops_exporter_up 1", text)
            self.assertIn("tqsdk_ops_disk_free_bytes", text)
            self.assertIn("tqsdk_ops_backup_count 1", text)
            self.assertIn("tqsdk_ops_backup_manifest_present 1", text)
            self.assertIn("tqsdk_ops_backup_latest_timestamp_seconds 1797315490.981", text)
            self.assertIn("tqsdk_ops_offsite_backup_count 1", text)
            self.assertIn("tqsdk_ops_offsite_backup_manifest_present 1", text)
            self.assertIn("tqsdk_ops_archive_ticks_files 1", text)
            self.assertIn("tqsdk_ops_archive_ticks_bytes 4", text)
            self.assertIn("tqsdk_ops_archive_db_bytes 20", text)
            self.assertIn("tqsdk_ops_archive_compact_ok 1", text)
            self.assertIn("tqsdk_ops_archive_compact_age_seconds", text)
            self.assertIn("tqsdk_ops_offsite_backup_age_seconds", text)
            self.assertIn("tqsdk_ops_archive_update_ok 1", text)
            self.assertIn("tqsdk_ops_archive_update_age_seconds", text)
            self.assertIn("tqsdk_ops_proxy_pool_nodes 2", text)
            self.assertIn("tqsdk_ops_proxy_pool_inbounds 2", text)
            self.assertIn("tqsdk_ops_proxy_pool_expected_ports 2", text)
            self.assertIn("tqsdk_ops_proxy_pool_listening_ports", text)

    def test_missing_manifest_is_reported(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            home = Path(tmp) / "home"
            make_backup(
                home / "archive" / "backups" / "backup_1797315490981",
                with_manifest=False,
            )
            text = ops_exporter.Collector(home).metrics_text()
            self.assertIn("tqsdk_ops_backup_manifest_present 0", text)
            self.assertIn("tqsdk_ops_backup_count 1", text)
            self.assertNotIn("tqsdk_ops_offsite_backup_count", text)
            self.assertNotIn("tqsdk_ops_certificate_expiry_timestamp_seconds", text)
            self.assertNotIn("tqsdk_ops_archive_compact_ok", text)
            self.assertNotIn("tqsdk_ops_archive_update_ok", text)
            self.assertNotIn("tqsdk_ops_proxy_pool_nodes", text)


if __name__ == "__main__":
    unittest.main()
