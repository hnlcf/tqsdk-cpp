#!/usr/bin/env python3
"""Serve the built TQSDK Board web app and proxy node/admin APIs.

The deployed web app (board/apps/web/dist) expects:
  - same-origin /api/*      -> tqsdk-node public REST/WebSocket (:18081)
  - same-origin /admin-api/* -> tqsdk-node admin REST (:18084)

This small stdlib-only gateway serves the static SPA and reverse-proxies both
HTTP and WebSocket upgrades. Bind it to loopback and expose it via SSH tunnel,
VPN or a TLS reverse proxy when remote access is needed.
"""

from __future__ import annotations

import argparse
import http.client
import json
import mimetypes
import os
import select
import socket
import sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import unquote, urlsplit


class WebConfig:
    def __init__(
        self,
        web_dir: Path,
        node_url: str,
        admin_url: str,
        bind: str,
        port: int,
    ) -> None:
        self.web_dir = web_dir.resolve()
        self.node_url = node_url.rstrip("/")
        self.admin_url = admin_url.rstrip("/")
        self.bind = bind
        self.port = port


def split_url(url: str) -> tuple[str, int, str]:
    parsed = urlsplit(url)
    if parsed.scheme not in ("http", "https"):
        raise ValueError(f"unsupported upstream URL: {url}")
    if parsed.scheme != "http":
        raise ValueError("tqsdk_web proxy supports http:// upstreams; put TLS in front")
    host = parsed.hostname or "127.0.0.1"
    port = parsed.port or 80
    return host, port, parsed.netloc


class WebHandler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = "tqsdk-web/1.0"
    config: WebConfig

    def log_message(self, fmt: str, *args: object) -> None:
        sys.stderr.write(
            "%s - - [%s] %s\n"
            % (self.address_string(), self.log_date_time_string(), fmt % args)
        )

    def do_OPTIONS(self) -> None:  # noqa: N802
        # Same-origin browser requests do not need CORS preflight. Proxy admin
        # OPTIONS to keep direct API behavior consistent when accessed remotely.
        if self.path.startswith("/admin-api"):
            self.proxy_http(self.config.admin_url, self.path[len("/admin-api") :] or "/")
            return
        if self.path.startswith("/api"):
            self.proxy_http(self.config.node_url, self.path[len("/api") :] or "/")
            return
        self.send_response(204)
        self.send_header("Content-Length", "0")
        self.end_headers()

    def do_GET(self) -> None:  # noqa: N802
        self.dispatch()

    def do_HEAD(self) -> None:  # noqa: N802
        self.dispatch()

    def do_POST(self) -> None:  # noqa: N802
        self.dispatch()

    def do_PUT(self) -> None:  # noqa: N802
        self.dispatch()

    def do_DELETE(self) -> None:  # noqa: N802
        self.dispatch()

    def dispatch(self) -> None:
        path = urlsplit(self.path).path
        if path == "/healthz":
            payload = json.dumps(
                {"ok": True, "service": "tqsdk-web", "web_dir": str(self.config.web_dir)}
            ).encode("utf-8")
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            if self.command != "HEAD":
                self.wfile.write(payload)
            return
        if path.startswith("/api"):
            if self.headers.get("Upgrade", "").lower() == "websocket":
                self.proxy_websocket(self.config.node_url, self.path[len("/api") :] or "/")
            else:
                self.proxy_http(self.config.node_url, self.path[len("/api") :] or "/")
            return
        if path.startswith("/admin-api"):
            self.proxy_http(self.config.admin_url, self.path[len("/admin-api") :] or "/")
            return
        self.serve_static(path)

    def proxy_http(self, target_base: str, target_path: str) -> None:
        host, port, netloc = split_url(target_base)
        length = int(self.headers.get("Content-Length", "0") or "0")
        body = self.rfile.read(length) if length > 0 else None
        headers: dict[str, str] = {}
        for key, value in self.headers.items():
            lower = key.lower()
            if lower in ("host", "connection", "proxy-connection", "transfer-encoding"):
                continue
            headers[key] = value
        headers["Host"] = netloc
        headers["Connection"] = "close"
        try:
            conn = http.client.HTTPConnection(host, port, timeout=60)
            conn.request(self.command, target_path, body=body, headers=headers)
            response = conn.getresponse()
            data = response.read()
            self.send_response(response.status, response.reason)
            for key, value in response.getheaders():
                lower = key.lower()
                if lower in ("connection", "transfer-encoding", "content-length"):
                    continue
                self.send_header(key, value)
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            if self.command != "HEAD":
                self.wfile.write(data)
            conn.close()
        except Exception as error:  # noqa: BLE001
            payload = json.dumps({"error": f"upstream request failed: {error}"}).encode("utf-8")
            self.send_response(502)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)

    def proxy_websocket(self, target_base: str, target_path: str) -> None:
        host, port, netloc = split_url(target_base)
        try:
            upstream = socket.create_connection((host, port), timeout=15)
        except OSError as error:
            payload = json.dumps({"error": f"websocket upstream failed: {error}"}).encode()
            self.send_response(502)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
            return
        lines = [f"GET {target_path} HTTP/1.1"]
        for key, value in self.headers.items():
            lower = key.lower()
            if lower == "host":
                lines.append(f"Host: {netloc}")
            elif lower in ("proxy-connection", "connection"):
                if lower == "connection":
                    lines.append(f"Connection: {value}")
            else:
                lines.append(f"{key}: {value}")
        if not any(line.lower().startswith("host:") for line in lines):
            lines.insert(1, f"Host: {netloc}")
        request = ("\r\n".join(lines) + "\r\n\r\n").encode("latin-1", errors="replace")
        upstream.settimeout(60)
        client = self.connection
        try:
            upstream.sendall(request)
            sockets = [client, upstream]
            while True:
                readable, _, _ = select.select(sockets, [], [], 120)
                if not readable:
                    break
                for source in readable:
                    try:
                        data = source.recv(65536)
                    except OSError:
                        data = b""
                    if not data:
                        return
                    destination = upstream if source is client else client
                    destination.sendall(data)
        except OSError:
            return
        finally:
            upstream.close()
            self.close_connection = True

    def serve_static(self, path: str) -> None:
        if self.command not in ("GET", "HEAD"):
            self.send_response(405)
            self.send_header("Content-Length", "0")
            self.end_headers()
            return
        relative = unquote(path).lstrip("/")
        web_root = self.config.web_dir
        candidate = (web_root / relative).resolve() if relative else web_root / "index.html"
        try:
            candidate.relative_to(web_root)
        except ValueError:
            self.send_error(403)
            return
        if not candidate.is_file():
            candidate = web_root / "index.html"
        if not candidate.is_file():
            self.send_error(404, "web bundle not deployed")
            return
        content_type = mimetypes.guess_type(str(candidate))[0] or "application/octet-stream"
        if candidate.suffix == ".js":
            content_type = "text/javascript"
        if candidate.suffix == ".css":
            content_type = "text/css"
        try:
            data = candidate.read_bytes()
        except OSError as error:
            self.send_error(500, str(error))
            return
        self.send_response(200)
        self.send_header("Content-Type", content_type)
        self.send_header(
            "Cache-Control",
            "no-cache" if candidate.name == "index.html" else "public, max-age=3600",
        )
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(data)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--home",
        default=os.environ.get("TQSDK_HOME", "/home/hnlcf/Applications/tqsdk"),
    )
    parser.add_argument("--web-dir", default="")
    parser.add_argument("--bind", default=os.environ.get("TQSDK_WEB_BIND", "127.0.0.1"))
    parser.add_argument(
        "--port", type=int, default=int(os.environ.get("TQSDK_WEB_PORT", "18085"))
    )
    parser.add_argument(
        "--node-url",
        default=os.environ.get("TQSDK_NODE_URL", "http://127.0.0.1:18081"),
    )
    parser.add_argument(
        "--admin-url",
        default=os.environ.get("TQSDK_ADMIN_URL", "http://127.0.0.1:18084"),
    )
    args = parser.parse_args()
    home = Path(args.home).resolve()
    web_dir = Path(args.web_dir).resolve() if args.web_dir else home / "web"
    if not (web_dir / "index.html").is_file():
        print(f"tqsdk-web: no web bundle at {web_dir} (run pnpm --dir board build)", file=sys.stderr)
        return 1
    config = WebConfig(
        web_dir=web_dir,
        node_url=args.node_url,
        admin_url=args.admin_url,
        bind=args.bind,
        port=args.port,
    )

    class Handler(WebHandler):
        pass

    Handler.config = config
    server = ThreadingHTTPServer((config.bind, config.port), Handler)
    server.daemon_threads = True
    print(
        f"tqsdk-web listening on http://{config.bind}:{config.port} "
        f"(web={config.web_dir}, node={config.node_url}, admin={config.admin_url})",
        file=sys.stderr,
        flush=True,
    )
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
