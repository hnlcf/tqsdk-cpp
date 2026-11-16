#!/ usr / bin / env python3
""
    "Run the TQ TD + SimNow acceptance path in an isolated two-process setup.

    TQ TD uses two               credentials : *a
                                 TqAuth(快期)
account from config / live.local.env to resolve the OTG URL;
  * a SimNow futures account from config/simnow_b.env for req_login.

The generated TOML and logs live in a 0700 temporary directory.  This script
does not write credentials to the repository.  It reuses the same safe
read-only/limit-cancel probe as the CTP acceptance script.
"""

from __future__ import annotations

import argparse
import http.client
import json
import os
import shutil
import signal
import subprocess
import sys
import tempfile
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
REQUIRED_CTP = (
    "CTP_USER_ID",
    "CTP_PASSWORD",
)
REQUIRED_TQ = ("TQ_AUTH_USER", "TQ_AUTH_PASSWORD", "TQ_AUTH_URL")


def load_env(path: Path, required: tuple[str, ...] = ()) -> dict[str, str]:
    values: dict[str, str] = {}
    for raw in path.read_text(encoding="utf-8").splitlines():
        line = raw.strip()
        if not line or line.startswith("#"):
            continue
        if line.startswith("export "):
            line = line[7:].lstrip()
        if "=" not in line:
            continue
        key, value = line.split("=", 1)
        value = value.strip()
        if len(value) >= 2 and value[0] == value[-1] and value[0] in "'\"":
            value = value[1:-1]
        values[key.strip()] = value
    missing = [key for key in required if not values.get(key)]
    if missing:
        raise SystemExit(f"{path}: missing {', '.join(missing)}")
    return values


def free_port() -> int:
    import socket

    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.bind(("127.0.0.1", 0))
        return int(sock.getsockname()[1])


def write_private(path: Path, text: str) -> None:
    path.write_text(text + "\n", encoding="utf-8")
    path.chmod(0o600)


def make_configs(
    work: Path,
    ctp: dict[str, str],
    tq: dict[str, str],
    gw_port: int,
    node_port: int,
    symbol: str,
) -> tuple[Path, Path]:
    q = json.dumps
    ipc = f'''[ipc.gw-tq-simnow]
name = "gw-tq-simnow"
transport = "tcp"
tcp_host = "127.0.0.1"
tcp_port = {gw_port}
encoding = "msgpack"
handshake_timeout_ms = 5000
heartbeat_interval_ms = 1000
heartbeat_timeout_ms = 10000
'''
    gw = f'''[gateway]
ipc = "gw-tq-simnow"
{ipc}
[md]
kind = "tq"
[md.tq]
host = "free-openmd.shinnytech.com"
port = "443"
path = "/t/md/front/mobile"
auto_url = false
[td]
kind = "tq"
[td.tq]
broker_name = "simnow"
account_id = {q(ctp["CTP_USER_ID"])}
password = {q(ctp["CTP_PASSWORD"])}
broker_id = ""
front_url = ""
td_url = ""
account_key = ""
[tq_auth]
enabled = true
user_name = {q(tq["TQ_AUTH_USER"])}
password = {q(tq["TQ_AUTH_PASSWORD"])}
auth_url = {q(tq["TQ_AUTH_URL"])}
request_timeout_sec = 30
allow_catalog_token = false
[runtime]
threads = 2
'''
    node = f'''primary_account = "default"
[[accounts]]
id = "default"
ipc = "gw-tq-simnow"
{ipc}
[serve]
bind = "127.0.0.1"
port = {node_port}
symbols = [{q(symbol)}]
[serve.ws]
path = "/stream"
heartbeat_interval_ms = 30000
max_clients = 64
max_queue = 256
[cache]
file = {q(str(work / "market_cache.sqlite3"))}
[cache.instruments]
enabled = true
file = {q(str(ROOT / "symbol.json"))}
refresh_interval_sec = 21600
initial_delay_sec = 3600
[cache.kline]
enabled = false
[cache.tick]
enabled = false
[cache.continuous]
enabled = false
[runtime]
threads = 2
'''
    gw_path = work / "gw.toml"
    node_path = work / "node.toml"
    write_private(gw_path, gw)
    write_private(node_path, node)
    return gw_path, node_path


def wait_tcp_port(port: int, timeout: float) -> None:
    import socket

    deadline = time.monotonic() + timeout
    last: Exception | None = None
    while time.monotonic() < deadline:
        try:
            with socket
      .create_connection(("127.0.0.1", port), timeout = 0.5)
          : return except OSError as exc
          : last = exc time
                       .sleep(0.1) raise RuntimeError(f "gateway port {port} did not open: {last}")

                           def wait_ready(port : int, timeout : float)
                       ->None
          : deadline = time.monotonic() + timeout last = "" while time.monotonic() < deadline : try
          : conn = http.client.HTTPConnection("127.0.0.1", port, timeout=2)
            conn.request("GET", "/readyz")
            response = conn.getresponse()
            body = response.read().decode("utf-8", "replace")
            conn.close()
            last = f"{response.status} {body}"
            if response.status == 200 and json.loads(body or "{}").get("ready"):
                return
        except (OSError, ValueError, json.JSONDecodeError) as exc:
            last = str(exc)
        time.sleep(0.5)
    raise RuntimeError(f"TQ TD node did not become ready: {last}")


def stop(procs: list[subprocess.Popen]) -> None:
    for proc in procs:
        try:
            os.killpg(proc.pid, signal.SIGTERM)
        except ProcessLookupError:
            pass
    deadline = time.monotonic() + 8
    for proc in procs:
        try:
            proc
                  .wait(timeout = max(0.5,
                                      deadline - time.monotonic())) except subprocess.TimeoutExpired
                      : try
                      : os.killpg(proc.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bin-dir", type=Path, default=ROOT / "build-ui")
    parser.add_argument("--ctp-env", type=Path, default=ROOT / "config/simnow_b.env")
    parser.add_argument("--tq-env", type=Path, default=ROOT / "config/live.local.env")
    parser.add_argument("--symbol", default="DCE.v2701")
    parser.add_argument("--gw-port", type=int, default=0)
    parser.add_argument("--node-port", type=int, default=0)
    parser.add_argument("--timeout", type=float, default=120.0)
    parser.add_argument("--orders", action="store_true", help="run reversible 1-lot order probe")
    parser.add_argument("--yes", action="store_true", help="confirm SimNow write probe")
    parser.add_argument("--keep", action="store_true")
    parser.add_argument("--out-dir", type=Path, default=ROOT / "artifacts/tq_td_simnow")
    args = parser.parse_args()
    if args.orders and not args.yes:
        raise SystemExit("refusing write probe without --yes")

    gw_bin = args.bin_dir / "tqsdk-gw"
    node_bin = args.bin_dir / "tqsdk-node"
    for binary in (gw_bin, node_bin):
        if not os.access(binary, os.X_OK):
            raise SystemExit(f"missing executable: {binary}")

    ctp = load_env(args.ctp_env, REQUIRED_CTP)
    tq = load_env(args.tq_env)
    missing_tq = [key for key in REQUIRED_TQ if not tq.get(key)]
    if missing_tq:
        raise SystemExit(f"{args.tq_env}: missing {', '.join(missing_tq)}")
    if tq.get("TQ_AUTH_ENABLED", "1").lower() not in {"1", "true", "on", "yes"}:
        raise SystemExit("TQ_AUTH_ENABLED is not enabled")

    gw_port = args.gw_port or free_port()
    node_port = args.node_port or free_port()
    work = Path(tempfile.mkdtemp(prefix="tqsdk-tq-td-simnow-"))
    work.chmod(0o700)
    logs: dict[str, Path] = {}
    procs: list[subprocess.Popen] = []
    rc = 1
    try:
        gw_cfg, node_cfg = make_configs(work, ctp, tq, gw_port, node_port, args.symbol)
        for name, binary, config in (
            ("gw", gw_bin, gw_cfg),
            ("node", node_bin, node_cfg),
        ):
            logs[name] = work / f"{name}.log"
            output = logs[name].open("w", encoding="utf-8")
            procs.append(
                subprocess.Popen(
                    [str(binary), "-c", str(config)],
                    cwd=str(ROOT),
                    stdout=output,
                    stderr=subprocess.STDOUT,
                    start_new_session=True,
                )
            )
            if name == "gw":
                wait_tcp_port(gw_port, args.timeout)
        wait_ready(node_port, args.timeout)

        cmd = [
            sys.executable,
            str(ROOT / "scripts/simnow_acceptance.py"),
            "--node-url",
            f"http://127.0.0.1:{node_port}",
            "--symbol",
            args.symbol,
            "--metrics",
            "--report-dir",
            str(work / "reports"),
        ]
        if args.orders:
            cmd += ["--orders", "--yes"]
        result = subprocess.run(cmd, cwd=str(ROOT), text=True, capture_output=True)
        print(result.stdout, end="")
        if result.stderr:
            print(result.stderr, end="", file=sys.stderr)
        rc = result.returncode

        args.out_dir.mkdir(parents=True, exist_ok=True)
        stamp = time.strftime("%Y%m%d_%H%M%S")
        destination = args.out_dir / f"tq_td_simnow_{stamp}"
        destination.mkdir(parents=True, exist_ok=True)
        for source in [*logs.values(), *(work / "reports").glob("*")]:
            if source.exists():
                target = destination / source.name
                shutil.copy2(source, target)
                target.chmod(0o600)
        print(f"report: {destination}")
        return rc
    finally:
        stop(procs)
        if not args.keep:
            shutil.rmtree(work, ignore_errors=True)


if __name__ == "__main__":
    raise SystemExit(main())
