#!/usr/bin/env python3
"""Wrapper tests for scripts/run_archive_compact.sh using a fake archive CLI."""

from __future__ import annotations

import json
import os
import stat
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SCRIPT = ROOT / "scripts" / "run_archive_compact.sh"


FAKE_CLI = """#!/usr/bin/env bash
set -euo pipefail
# Args: -c <config> <command...>
shift 2
case "$1" in
  compact)
    echo '{"id":"job-7","kind":"compact_ticks","state":"queued"}'
    ;;
  job)
    case "$2" in
      get)
        case "${FAKE_JOB_MODE:-done}" in
          done)
            echo '{"id":"job-7","kind":"compact_ticks","state":"done","message":"compacted 2 partitions, removed 4 files","updated_ns":1}'
            ;;
          running-then-done)
            marker="${FAKE_STATE_FILE:?}"
            if [[ -f "$marker" ]]; then
              echo '{"id":"job-7","kind":"compact_ticks","state":"done","message":"compacted 1 partitions, removed 2 files","updated_ns":2}'
            else
              : > "$marker"
              echo '{"id":"job-7","kind":"compact_ticks","state":"running","message":"","updated_ns":1}'
            fi
            ;;
          *)
            echo '{"id":"job-7","kind":"compact_ticks","state":"failed","message":"disk error","updated_ns":2}'
            ;;
        esac
        ;;
      *) exit 2 ;;
    esac
    ;;
  *) exit 2 ;;
esac
"""


def install_fake_cli(home: Path) -> None:
    cli = home / "bin" / "tqsdk-archive-cli"
    cli.parent.mkdir(parents=True, exist_ok=True)
    cli.write_text(FAKE_CLI, encoding="utf-8")
    cli.chmod(cli.stat().st_mode | stat.S_IXUSR)
    config = home / "config" / "archive.toml"
    config.parent.mkdir(parents=True, exist_ok=True)
    config.write_text("# fake\n", encoding="utf-8")


class ArchiveCompactTests(unittest.TestCase):
    def run_script(self, home: Path, extra_env: dict[str, str]) -> subprocess.CompletedProcess[str]:
        env = os.environ.copy()
        env.update(
            {
                "TQSDK_HOME": str(home),
                "TQSDK_COMPACT_POLL_SECONDS": "0",
                "TQSDK_COMPACT_TIMEOUT_SECONDS": "2",
            }
        )
        env.update(extra_env)
        return subprocess.run([str(SCRIPT)], capture_output=True, text=True, env=env)

    def test_done_job_writes_summary(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            home = Path(tmp)
            install_fake_cli(home)
            proc = self.run_script(home, {"FAKE_JOB_MODE": "done"})
            self.assertEqual(proc.returncode, 0, proc.stderr)
            result = json.loads(proc.stdout)
            self.assertEqual(result["state"], "done")
            summary = json.loads((home / "logs" / "archive_compact" / "last-run.json").read_text())
            self.assertTrue(summary["ok"])
            self.assertEqual(summary["job_id"], "job-7")
            self.assertIn("compacted", summary["message"])

    def test_polls_until_done_and_failed_job_fails(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            home = Path(tmp)
            install_fake_cli(home)
            marker = home / "marker"
            proc = self.run_script(
                home,
                {"FAKE_JOB_MODE": "running-then-done", "FAKE_STATE_FILE": str(marker)},
            )
            self.assertEqual(proc.returncode, 0, proc.stderr)
            self.assertTrue(marker.exists())
            proc = self.run_script(home, {"FAKE_JOB_MODE": "failed"})
            self.assertNotEqual(proc.returncode, 0)
            summary = json.loads((home / "logs" / "archive_compact" / "last-run.json").read_text())
            self.assertFalse(summary["ok"])
            self.assertEqual(summary["state"], "failed")


if __name__ == "__main__":
    unittest.main()
