#!/usr/bin/env python3
"""Structural tests for the generated TQSDK OpenAPI specification."""

from __future__ import annotations

import json
import re
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SPEC_JSON = ROOT / "docs" / "openapi" / "tqsdk.openapi.json"
SPEC_YAML = ROOT / "docs" / "openapi" / "tqsdk.openapi.yaml"
REST_INVENTORY = ROOT / "contracts" / "inventory" / "rest_node.json"

HTTP_METHODS = {"get", "put", "post", "delete", "options", "head", "patch", "trace"}


class OpenApiSpecTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.spec = json.loads(SPEC_JSON.read_text(encoding="utf-8"))
        cls.inventory = json.loads(REST_INVENTORY.read_text(encoding="utf-8"))

    def test_version_and_info(self) -> None:
        self.assertEqual(self.spec["openapi"], "3.1.0")
        self.assertEqual(self.spec["info"]["title"], "TQSDK Backend API")
        self.assertIn("description", self.spec["info"])
        self.assertGreaterEqual(len(self.spec["servers"]), 2)

    def test_all_frozen_node_routes_are_present(self) -> None:
        for route in self.inventory["routes"]:
            method = route["method"].lower()
            path = route["path"]
            self.assertIn(path, self.spec["paths"], f"missing path {path}")
            self.assertIn(method, self.spec["paths"][path], f"missing {method.upper()} {path}")

    def test_admin_agent_archive_endpoints_present(self) -> None:
        expected = {
            "get": [
                "/admin/status",
                "/admin/audit",
                "/admin/metrics",
                "/admin/hosts",
                "/admin/gateways",
                "/admin/gateways/{id}",
                "/admin/accounts",
                "/admin/archive/status",
                "/v1/info",
                "/v1/gateways",
                "/v1/gateways/{id}",
                "/v1/status",
                "/v1/klines",
                "/v1/coverage",
                "/v1/ticks",
                "/v1/jobs",
                "/v1/jobs/{id}",
                "/v1/services/tick",
            ],
            "post": [
                "/admin/hosts",
                "/admin/gateways",
                "/admin/gateways/{id}/restart",
                "/admin/accounts",
                "/admin/archive/backup",
                "/v1/backup",
                "/v1/ticks/ingest",
                "/v1/jobs",
                "/v1/jobs/{id}/cancel",
                "/v1/services/tick/start",
                "/v1/services/tick/stop",
                "/v1/gateways/{id}/restart",
            ],
            "put": [
                "/admin/gateways/{id}",
                "/admin/market-data",
                "/v1/gateways/{id}",
            ],
            "delete": [
                "/admin/hosts/{id}",
                "/admin/gateways/{id}",
                "/admin/accounts/{id}",
                "/v1/gateways/{id}",
            ],
        }
        for method, paths in expected.items():
            for path in paths:
                self.assertIn(method, self.spec["paths"].get(path, {}), f"missing {method.upper()} {path}")

    def test_documentation_and_websocket_paths_present(self) -> None:
        for path in ("/openapi.json", "/openapi.yaml", "/docs", "/stream", "/healthz", "/metrics"):
            self.assertIn(path, self.spec["paths"])
        stream = self.spec["paths"]["/stream"]["get"]
        self.assertIn("x-tqsdk-websocket", stream)
        self.assertIn("101", stream["responses"])
        self.assertIn("x-tqsdk-websocket", self.spec)
        self.assertIn("x-tqsdk-ipc", self.spec)
        self.assertIn("client_messages", self.spec["x-tqsdk-websocket"])
        self.assertIn("server_messages", self.spec["x-tqsdk-websocket"])

    def test_operation_ids_unique_and_path_parameters_declared(self) -> None:
        seen: set[str] = set()
        for path, item in self.spec["paths"].items():
            placeholders = set(re.findall(r"\{([^}]+)\}", path))
            for method, operation in item.items():
                if method not in HTTP_METHODS:
                    continue
                operation_id = operation.get("operationId")
                self.assertTrue(operation_id, f"{method} {path} missing operationId")
                self.assertNotIn(operation_id, seen, f"duplicate operationId {operation_id}")
                seen.add(operation_id)
                params = {
                    param["name"]
                    for param in operation.get("parameters", [])
                    if param.get("in") == "path"
                }
                self.assertEqual(placeholders, params, f"path params mismatch for {method} {path}")
                self.assertIn("responses", operation)
                self.assertTrue(operation.get("summary"), f"missing summary for {method} {path}")
        self.assertGreaterEqual(len(seen), 90)

    def test_schema_refs_and_security_schemes_resolve(self) -> None:
        schema_names = set(self.spec["components"]["schemas"])
        security_names = set(self.spec["components"]["securitySchemes"])
        unresolved: list[str] = []

        def walk(node, context: str = "") -> None:
            if isinstance(node, dict):
                target = node.get("$ref")
                if isinstance(target, str) and target.startswith("#/components/schemas/"):
                    name = target.rsplit("/", 1)[-1]
                    if name not in schema_names:
                        unresolved.append(f"{context}: {target}")
                for key, value in node.items():
                    walk(value, f"{context}.{key}")
            elif isinstance(node, list):
                for index, value in enumerate(node):
                    walk(value, f"{context}[{index}]")

        walk(self.spec)
        self.assertEqual(unresolved, [])
        for item in self.spec["paths"].values():
            for operation in item.values():
                if not isinstance(operation, dict):
                    continue
                for requirement in operation.get("security", []):
                    for scheme in requirement:
                        self.assertIn(scheme, security_names, f"unknown security scheme {scheme}")

    def test_yaml_matches_json_when_pyyaml_available(self) -> None:
        try:
            import yaml
        except ImportError:
            self.skipTest("PyYAML not installed")
        yaml_spec = yaml.safe_load(SPEC_YAML.read_text(encoding="utf-8"))
        self.assertEqual(yaml_spec, self.spec)


if __name__ == "__main__":
    unittest.main()
