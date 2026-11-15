#!/usr/bin/env python3
"""Process-level regression: tqsdk-gw must exit promptly on SIGINT.

The test intentionally drives real binaries and real sockets; the C++ unit
tests cannot catch a moved-from gateway object in the signal handler.
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
import signal
import socket
import subprocess
import sys
import tempfile
import time
from pathlib import Path


def free_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.bind(("127.0.0.1", 0))
        return int(sock.getsockname()[1])


def wait_port(host: str, port: int, timeout: float) -> bool:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            with socket.create_connection((host, port), timeout=0.2):
                return True
        except OSError:
            time.sleep(0.05)
    return False


def wait_exit(proc: subprocess.Popen[bytes], timeout: float) -> int:
    try:
        return proc.wait(timeout=timeout)
    except subprocess.TimeoutExpired:
        proc.kill()
        proc.wait(timeout=2)
        return -999


def write_common(path: Path, host: str, port: int, tls: bool, pki: Path | None = None) -> None:
    tls_text = ""
    if tls:
        assert pki is not None
        tls_text = f"""
[ipc.test.tls]
enabled = true
ca_file = "{pki / 'ca.crt'}"
server_name = "localhost"
verify_peer = true
require_client_cert = true
min_version = "1.3"
[ipc.test.tls.gateway]
cert_file = "{pki / 'server.crt'}"
key_file = "{pki / 'server.key'}"
[ipc.test.tls.node]
cert_file = "{pki / 'client.crt'}"
key_file = "{pki / 'client.key'}"
"""
    group = f"""
[ipc.test]
name = "test-gw"
transport = "tcp"
tcp_host = {json.dumps(host)}
tcp_port = {port}
encoding = "msgpack"
handshake_timeout_ms = 5000
heartbeat_interval_ms = 1000
heartbeat_timeout_ms = 5000
{tls_text}
"""
    (path / "group.txt").write_text(group, encoding="utf-8")


def write_configs(directory: Path, host: str, port: int, node_port: int, tls: bool, pki: Path | None) -> None:
    write_common(directory, host, port, tls, pki)
    group = (directory / "group.txt").read_text(encoding="utf-8")
    (directory / "gw.toml").write_text(
        f"""
[gateway]
ipc = "test"
{group}
[md]
kind = "none"
[td]
kind = "sim"
[td.sim]
initial_balance = 1000000.0
[runtime]
threads = 2
""",
        encoding="utf-8",
    )
    (directory / "node.toml").write_text(
        f"""
primary_account = "default"
[[accounts]]
id = "default"
ipc = "test"
{group}
[serve]
bind = "127.0.0.1"
port = {node_port}
[cache.instruments]
enabled = false
[cache.kline]
enabled = false
[cache.tick]
enabled = false
[cache.continuous]
enabled = false
[runtime]
threads = 2
""",
        encoding="utf-8",
    )


def run_cmd(cmd: list[str]) -> None:
    subprocess.run(cmd, check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def generate_pki(root: Path) -> None:
    root.mkdir(parents=True, exist_ok=True)
    run_cmd(
        [
            "openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes",
            "-keyout", str(root / "ca.key"), "-out", str(root / "ca.crt"),
            "-subj", "/CN=tqsdk-test-ca", "-days", "1",
        ]
    )
    server_ext = root / "server.ext"
    server_ext.write_text(
        "subjectAltName=DNS:localhost,IP:127.0.0.1\nextendedKeyUsage=serverAuth\n",
        encoding="utf-8",
    )
    client_ext = root / "client.ext"
    client_ext.write_text("extendedKeyUsage=clientAuth\n", encoding="utf-8")
    for name, cn, ext in (
        ("server", "localhost", server_ext),
        ("client", "node-a", client_ext),
    ):
        run_cmd(
            [
                "openssl", "req", "-newkey", "rsa:2048", "-nodes",
                "-keyout", str(root / f"{name}.key"),
                "-out", str(root / f"{name}.csr"),
                "-subj", f"/CN={cn}",
            ]
        )
        run_cmd(
            [
                "openssl", "x509", "-req", "-in", str(root / f"{name}.csr"),
                "-CA", str(root / "ca.crt"), "-CAkey", str(root / "ca.key"),
                "-CAcreateserial", "-out", str(root / f"{name}.crt"),
                "-days", "1", "-sha256", "-extfile", str(ext),
            ]
        )


class Case:
    def __init__(self, gw: Path, node: Path, root: Path, tls: bool, host: str = "127.0.0.1") -> None:
        self.gw = gw
        self.node = node
        self.root = root
        self.tls = tls
        self.host = host
        self.log_dir = root / (("tls-" + host) if tls else "plain").replace(":", "_")
        self.log_dir.mkdir(parents=True, exist_ok=True)

    def spawn(self, argv: list[str], log_name: str) -> tuple[subprocess.Popen[bytes], object]:
        log = open(self.log_dir / log_name, "wb")
        env = os.environ.copy()
        # This test validates process lifecycle, not allocator cleanup. The
        # ASan unit-test run covers leaks; OpenSSL has process-lifetime globals
        # that would otherwise make the child exit with SIGABRT.
        if "ASAN_OPTIONS" in env:
            options = [part for part in env["ASAN_OPTIONS"].split(":") if part]
            options = [part for part in options if not part.startswith("detect_leaks=")]
            options.append("detect_leaks=0")
            env["ASAN_OPTIONS"] = ":".join(options)
        proc = subprocess.Popen(
            argv,
            cwd=str(self.root),
            stdout=log,
            stderr=subprocess.STDOUT,
            env=env,
            start_new_session=True,
        )
        return proc, log

    def run(self) -> None:
        port = free_port()
        node_port = free_port()
        pki = (self.log_dir / "pki") if self.tls else None
        if pki is not None:
            if shutil.which("openssl") is None:
                print("SKIP TLS shutdown: openssl CLI not found")
                return
            generate_pki(pki)
        write_configs(self.log_dir, self.host, port, node_port, self.tls, pki)

        gw, gw_log = self.spawn(
            [str(self.gw), "-c", str(self.log_dir)], "gw.log"
        )
        try:
            if not wait_port(self.host, port, 30):
                raise RuntimeError("gateway port did not open")
            node = None
            node_log = None
            try:
                node, node_log = self.spawn(
                    [str(self.node), "-c", str(self.log_dir)], "node.log"
                )
                if not wait_port("127.0.0.1", node_port, 30):
                    raise RuntimeError("node HTTP port did not open")
            except Exception:
                if node is not None:
                    node.kill()
                    node.wait(timeout=2)
                raise
            finally:
                if node_log is not None:
                    node_log.close()

            gw.send_signal(signal.SIGINT)
            rc = wait_exit(gw, 4)
            if rc != 0:
                raise RuntimeError(f"gateway exit code {rc}, expected 0")

            if node is not None:
                node.send_signal(signal.SIGTERM)
                node_rc = wait_exit(node, 4)
                if node_rc != 0:
                    raise RuntimeError(f"node exit code {node_rc}, expected 0")
        finally:
            if gw.poll() is None:
                gw.kill()
                gw.wait(timeout=2)
            gw_log.close()
            if os.environ.get("TQSDK_KEEP_SHUTDOWN_LOGS"):
                print(f"shutdown logs: {self.log_dir}")


def non_loopback_host() -> str | None:
    candidates: list[str] = []
    try:
        for info in socket.getaddrinfo(socket.gethostname(), None, socket.AF_INET):
            candidates.append(str(info[4][0]))
    except OSError:
        pass
    try:
        output = subprocess.check_output(
            ["ip", "-4", "route", "get", "1.1.1.1"], text=True, stderr=subprocess.DEVNULL
        )
        parts = output.split()
        if "src" in parts:
            candidates.append(parts[parts.index("src") + 1])
    except (OSError, subprocess.SubprocessError):
        pass
    for host in candidates:
        if host and not host.startswith("127.") and not host.startswith("169.254.") and host != "0.0.0.0":
            return host
    return None


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--gw", required=True)
    parser.add_argument("--node", required=True)
    parser.add_argument("--auto-cross-host", action="store_true",
                        help="Run one TLS case over a non-loopback local IPv4 address")
    args = parser.parse_args()

    gw = Path(args.gw).resolve()
    node = Path(args.node).resolve()
    if not gw.is_file() or not node.is_file():
        print("missing gateway/node binary", file=sys.stderr)
        return 2

    if args.auto_cross_host:
        host = non_loopback_host()
        if host is None:
            print("SKIP cross-host TLS: no non-loopback IPv4 address found")
            return 0
        print(f"cross-host TLS address: {host}")
        with tempfile.TemporaryDirectory(prefix="tqsdk_cross_") as temp:
            root = Path(temp)
            Case(gw, node, root, tls=True, host=host).run()
    elif os.environ.get("TQSDK_KEEP_SHUTDOWN_LOGS"):
        root = Path(tempfile.mkdtemp(prefix="tqsdk_shutdown_"))
        try:
            Case(gw, node, root, tls=False).run()
            Case(gw, node, root, tls=True).run()
        finally:
            print(f"shutdown root: {root}")
    else:
        with tempfile.TemporaryDirectory(prefix="tqsdk_shutdown_") as temp:
            root = Path(temp)
            Case(gw, node, root, tls=False).run()
            Case(gw, node, root, tls=True).run()
    print("gateway shutdown regression: PASS")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
