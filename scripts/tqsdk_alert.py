#!/usr/bin/env python3
"""Record local alerts with deduplication, silences, escalation and webhook delivery.

Alerts are appended as JSON lines to $TQSDK_HOME/logs/alerts.jsonl. State is
kept in logs/alert_state.json and silences in logs/alert_silences.json.

Actions:
  emit (default)   emit an alert
  silence          add a temporary silence (requires --source/--silence-minutes)
  list-silences    print active silences

Environment:
  TQSDK_HOME                       deployment root
  TQSDK_ALERT_WEBHOOK_URL          optional JSON webhook
  TQSDK_ALERT_WEBHOOK_TOKEN        optional Bearer token for the webhook
  TQSDK_ALERT_WEBHOOK_RETRIES      retry count for webhook (default 2)
  TQSDK_ALERT_DEDUP_WINDOW         dedup window seconds (default 300, 0 disables)
  TQSDK_ALERT_ESCALATE_AFTER       repeat count before critical escalation (default 3, 0 disables)
"""

from __future__ import annotations

import argparse
import contextlib
import fcntl
import json
import os
import sys
import time
import urllib.error
import urllib.request
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Iterator


def iso_now() -> str:
    return datetime.now(timezone.utc).astimezone().isoformat(timespec="seconds")


def ms_now() -> int:
    return int(time.time() * 1000)


def read_json(path: Path, fallback: Any) -> Any:
    try:
        raw = path.read_text(encoding="utf-8")
    except FileNotFoundError:
        return fallback
    except OSError:
        return fallback
    if not raw.strip():
        return fallback
    try:
        return json.loads(raw)
    except json.JSONDecodeError:
        return fallback


def write_json_private(path: Path, value: Any) -> None:
    data = json.dumps(value, ensure_ascii=False, indent=2).encode("utf-8")
    tmp = path.with_name(f".{path.name}.tmp.{os.getpid()}")
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    try:
        with os.fdopen(fd, "wb") as handle:
            handle.write(data)
            handle.flush()
            os.fsync(handle.fileno())
        os.replace(tmp, path)
        os.chmod(path, 0o600)
    finally:
        with contextlib.suppress(FileNotFoundError):
            tmp.unlink()


def append_alert(path: Path, entry: dict[str, Any]) -> None:
    line = (json.dumps(entry, ensure_ascii=False) + "\n").encode("utf-8")
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_APPEND, 0o600)
    try:
        os.write(fd, line)
    finally:
        os.close(fd)
        with contextlib.suppress(OSError):
            os.chmod(path, 0o600)


@contextlib.contextmanager
def file_lock(path: Path) -> Iterator[None]:
    fd = os.open(path, os.O_CREAT | os.O_RDWR, 0o600)
    try:
        fcntl.flock(fd, fcntl.LOCK_EX)
        yield
    finally:
        with contextlib.suppress(OSError):
            fcntl.flock(fd, fcntl.LOCK_UN)
        os.close(fd)


def active_silences(path: Path, now: float) -> list[dict[str, Any]]:
    silences = read_json(path, [])
    if not isinstance(silences, list):
        return []
    return [
        item
        for item in silences
        if isinstance(item, dict) and float(item.get("until_epoch", 0)) > now
    ]


def silence_matches(silence: dict[str, Any], source: str, message: str, details: Any) -> bool:
    target_source = str(silence.get("source", ""))
    if target_source not in ("", "*") and target_source != source:
        return False
    match = str(silence.get("match", "")).strip().lower()
    if not match:
        return True
    haystack = f"{source} {message} {json.dumps(details, ensure_ascii=False)}".lower()
    return match in haystack


def deliver_webhook(
    url: str,
    token: str,
    entry: dict[str, Any],
    retries: int,
) -> None:
    if not url:
        return
    payload = json.dumps(entry, ensure_ascii=False).encode("utf-8")
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = f"Bearer {token}"
    attempts = max(1, retries + 1)
    for attempt in range(attempts):
        try:
            request = urllib.request.Request(url, data=payload, headers=headers, method="POST")
            with urllib.request.urlopen(request, timeout=5):
                pass
            return
        except Exception as error:  # noqa: BLE001 - alerting must not fail callers
            print(
                f"alert webhook attempt {attempt + 1}/{attempts} failed: {error}",
                file=sys.stderr,
            )
            if attempt + 1 < attempts:
                time.sleep(0.5 * (attempt + 1))


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--home",
        default=os.environ.get("TQSDK_HOME", "/home/hnlcf/Applications/tqsdk"),
    )
    parser.add_argument(
        "--action", choices=["emit", "silence", "list-silences"], default="emit"
    )
    parser.add_argument("--source", default="")
    parser.add_argument("--severity", default="error")
    parser.add_argument("--message", default="")
    parser.add_argument("--details", default="", help="optional JSON details")
    parser.add_argument("--dedup-key", default="")
    parser.add_argument(
        "--dedup-window",
        type=int,
        default=int(os.environ.get("TQSDK_ALERT_DEDUP_WINDOW", "300")),
    )
    parser.add_argument(
        "--escalate-after",
        type=int,
        default=int(os.environ.get("TQSDK_ALERT_ESCALATE_AFTER", "3")),
    )
    parser.add_argument(
        "--webhook", default=os.environ.get("TQSDK_ALERT_WEBHOOK_URL", "")
    )
    parser.add_argument(
        "--webhook-token", default=os.environ.get("TQSDK_ALERT_WEBHOOK_TOKEN", "")
    )
    parser.add_argument(
        "--webhook-retries",
        type=int,
        default=int(os.environ.get("TQSDK_ALERT_WEBHOOK_RETRIES", "2")),
    )
    parser.add_argument("--silence-minutes", type=int, default=60)
    parser.add_argument("--match", default="", help="substring match for silence")
    parser.add_argument("--reason", default="")
    args = parser.parse_args()

    if args.action == "list-silences":
        log_dir = (Path(args.home) / "logs").resolve()
        log_dir.mkdir(parents=True, exist_ok=True)
        now = time.time()
        silences = active_silences(log_dir / "alert_silences.json", now)
        print(json.dumps(silences, ensure_ascii=False, indent=2))
        return 0

    if not args.source:
        print("--source is required", file=sys.stderr)
        return 2

    log_dir = Path(args.home) / "logs"
    log_dir.mkdir(parents=True, exist_ok=True)
    lock_path = log_dir / ".alert.lock"
    state_path = log_dir / "alert_state.json"
    silence_path = log_dir / "alert_silences.json"
    alert_path = log_dir / "alerts.jsonl"

    if args.action == "silence":
        now = time.time()
        entry = {
            "source": args.source,
            "match": args.match,
            "reason": args.reason,
            "created": iso_now(),
            "until_epoch": now + max(1, args.silence_minutes) * 60,
            "until": datetime.fromtimestamp(
                now + max(1, args.silence_minutes) * 60, timezone.utc
            )
            .astimezone()
            .isoformat(timespec="seconds"),
        }
        with file_lock(lock_path):
            silences = active_silences(silence_path, now)
            silences.append(entry)
            write_json_private(silence_path, silences)
        print(json.dumps(entry, ensure_ascii=False))
        return 0

    if not args.message:
        print("--message is required for emit", file=sys.stderr)
        return 2

    details = None
    if args.details:
        try:
            details = json.loads(args.details)
        except json.JSONDecodeError:
            details = {"raw": args.details}

    key = args.dedup_key or f"{args.source}:{args.message}"
    recovery = (
        args.severity == "info"
        and ("recovered" in args.message.lower() or "recovery" in args.message.lower())
    )
    now = time.time()
    now_ms = ms_now()
    emitted: dict[str, Any] | None = None
    suppressed_reason = ""
    matched_silence: dict[str, Any] | None = None

    with file_lock(lock_path):
        silences = active_silences(silence_path, now)
        for silence in silences:
            if silence_matches(silence, args.source, args.message, details):
                matched_silence = silence
                break
        if matched_silence is not None:
            print(
                json.dumps(
                    {
                        "suppressed": "silence",
                        "source": args.source,
                        "message": args.message,
                        "silence": matched_silence,
                    },
                    ensure_ascii=False,
                )
            )
            return 0

        state = read_json(state_path, {})
        if not isinstance(state, dict):
            state = {}
        if recovery:
            state = {
                entry_key: value
                for entry_key, value in state.items()
                if not isinstance(value, dict) or value.get("source") != args.source
            }
        elif args.severity != "info" and args.dedup_window > 0:
            existing = state.get(key)
            if isinstance(existing, dict):
                last_ms = int(existing.get("last_emitted_ms", 0))
                if now_ms - last_ms < args.dedup_window * 1000:
                    suppressed = int(existing.get("suppressed", 0)) + 1
                    existing["suppressed"] = suppressed
                    existing["last_seen_ms"] = now_ms
                    if (
                        args.escalate_after > 0
                        and suppressed >= args.escalate_after
                        and not existing.get("escalated", False)
                    ):
                        existing["escalated"] = True
                        existing["last_emitted_ms"] = now_ms
                        state[key] = existing
                        write_json_private(state_path, state)
                        emitted = {
                            "ts": iso_now(),
                            "severity": "critical",
                            "source": args.source,
                            "message": f"[escalated x{1 + suppressed}] {args.message}",
                            "details": details,
                            "dedup_key": key,
                            "repeat_count": 1 + suppressed,
                            "escalated": True,
                        }
                    else:
                        state[key] = existing
                        write_json_private(state_path, state)
                        print(
                            json.dumps(
                                {
                                    "suppressed": "dedup",
                                    "dedup_key": key,
                                    "repeat_count": 1 + suppressed,
                                    "window_seconds": args.dedup_window,
                                },
                                ensure_ascii=False,
                            )
                        )
                        return 0

        if emitted is None:
            emitted = {
                "ts": iso_now(),
                "severity": args.severity,
                "source": args.source,
                "message": args.message,
                "details": details,
                "dedup_key": key,
                "repeat_count": 1,
                "escalated": False,
            }
            if args.severity != "info":
                state[key] = {
                    "source": args.source,
                    "message": args.message,
                    "last_emitted_ms": now_ms,
                    "last_seen_ms": now_ms,
                    "suppressed": 0,
                    "escalated": False,
                }
                write_json_private(state_path, state)
            elif recovery or state:
                write_json_private(state_path, state)
        append_alert(alert_path, emitted)

    deliver_webhook(args.webhook, args.webhook_token, emitted, args.webhook_retries)
    print(json.dumps(emitted, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
