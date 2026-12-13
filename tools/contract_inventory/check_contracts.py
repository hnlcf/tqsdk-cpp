#!/usr/bin/env python3
"""Verify that the frozen Phase 0 inventory still matches the C++ source.

This checker is intentionally conservative and dependency-free. It does not
parse C++ fully; it verifies the high-value contract anchors that a Rust
rewrite could silently change:

  * REST route method/path pairs in HttpServer::setup_routes()
  * IPC FrameType names and numeric values
  * WS client/server message structs and discriminators
  * config key literals used by the gw/node/archive parsers
  * SQL schema files and CREATE TABLE names
  * enum spellings in include/tqsdk/base/types.h

Exit code 0 means the inventory is consistent with this checkout.
"""

from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
INVENTORY = ROOT / "contracts" / "inventory"


class Checker:
    def __init__(self) -> None:
        self.errors: list[str] = []
        self.checks: list[str] = []

    def fail(self, message: str) -> None:
        self.errors.append(message)

    def ok(self, message: str) -> None:
        self.checks.append(message)

    def load(self, name: str) -> dict:
        path = INVENTORY / name
        try:
            return json.loads(path.read_text(encoding="utf-8"))
        except FileNotFoundError:
            self.fail(f"missing inventory file: {path.relative_to(ROOT)}")
        except json.JSONDecodeError as exc:
            self.fail(f"invalid JSON in {path.relative_to(ROOT)}: {exc}")
        return {}


def relative(path: Path) -> str:
    try:
        return str(path.relative_to(ROOT))
    except ValueError:
        return str(path)


def golden_case_ids(checker: "Checker") -> set[str]:
    ids: set[str] = set()
    root = ROOT / "contracts" / "golden"
    for path in sorted(root.glob("**/*.jsonl")):
        for line_number, line in enumerate(path.read_text(encoding="utf-8").splitlines(), 1):
            if not line.strip():
                continue
            try:
                record = json.loads(line)
            except json.JSONDecodeError as exc:
                checker.fail(f"{relative(path)}:{line_number}: invalid golden JSON: {exc}")
                continue
            case_id = record.get("case_id")
            if not isinstance(case_id, str) or not case_id:
                checker.fail(f"{relative(path)}:{line_number}: missing case_id")
                continue
            if case_id in ids:
                checker.fail(f"duplicate golden case_id: {case_id}")
            ids.add(case_id)
    return ids


def route_pairs() -> tuple[list[tuple[str, str]], list[str]]:
    source = (ROOT / "src/node/serve/http_routes.cpp").read_text(encoding="utf-8")
    start = source.find("void HttpServer::setup_routes()")
    if start < 0:
        return [], ["src/node/serve/http_routes.cpp has no setup_routes()"]
    block = source[start:]

    verb_map = {
        "get": "GET",
        "post": "POST",
        "delete_": "DELETE",
        "put": "PUT",
        "patch": "PATCH",
    }
    pairs: list[tuple[str, str]] = []
    for verb, path in re.findall(
        r"\{\s*http::verb::(get|post|delete_|put|patch)\s*,\s*\"([^\"]+)\"", block
    ):
        pairs.append((verb_map[verb], path))

    # The WebSocket route is the one non-literal path in the table.
    ws_variable = re.findall(
        r"\{\s*http::verb::(get|post|delete_|put|patch)\s*,\s*([A-Za-z_]\w*)\s*,", block
    )
    errors: list[str] = []
    for verb, name in ws_variable:
        if name != "ws_path":
            errors.append(f"unexpected variable route path '{name}' ({verb})")
    if re.search(r"\{\s*http::verb::get\s*,\s*ws_path\s*,", block):
        pairs.append(("GET", "/stream"))
    else:
        errors.append("GET ws_path route not found in setup_routes()")
    return pairs, errors


def check_rest(checker: Checker, data: dict) -> None:
    routes = data.get("routes", [])
    if not isinstance(routes, list):
        checker.fail("rest_node.json routes must be an array")
        return

    ids: set[str] = set()
    golden_ids = golden_case_ids(checker)
    inventory_pairs: list[tuple[str, str]] = []
    for route in routes:
        rid = route.get("id", "<missing>")
        if rid in ids:
            checker.fail(f"duplicate REST route id: {rid}")
        ids.add(rid)
        for key in ("method", "path", "handler", "response"):
            if key not in route:
                checker.fail(f"{rid}: missing route key '{key}'")
        golden_cases = route.get("golden_cases")
        if not isinstance(golden_cases, list):
            checker.fail(f"{rid}: golden_cases must be an array")
        else:
            for case_id in golden_cases:
                if case_id not in golden_ids:
                    checker.fail(f"{rid}: golden case '{case_id}' does not exist")
        method = route.get("method")
        path = route.get("path")
        if method not in {"GET", "POST", "DELETE", "PUT", "PATCH", "ANY"}:
            checker.fail(f"{rid}: unsupported method {method!r}")
        if not isinstance(path, str) or not path.startswith("/"):
            checker.fail(f"{rid}: path must start with '/'")
        inventory_pairs.append((method, path))
        handler = route.get("handler", "")
        served = ROOT / "src/node/serve"
        handler_found = any(
            f"handlers->{handler}(" in p.read_text(encoding="utf-8", errors="replace")
            or f"RouteHandlers::{handler}(" in p.read_text(encoding="utf-8", errors="replace")
            for p in served.glob("*.cpp")
        )
        if handler and not handler_found:
            checker.fail(f"{rid}: handler '{handler}' not found in src/node/serve/*.cpp")

    source_pairs, source_errors = route_pairs()
    for error in source_errors:
        checker.fail(error)
    if len(source_pairs) != len(set(source_pairs)):
        checker.fail("duplicate method/path pair in C++ route table")
    inventory_set = set(inventory_pairs)
    source_set = set(source_pairs)
    missing_in_inventory = sorted(source_set - inventory_set)
    stale_in_inventory = sorted(inventory_set - source_set)
    for method, path in missing_in_inventory:
        checker.fail(f"C++ route not frozen in REST inventory: {method} {path}")
    for method, path in stale_in_inventory:
        checker.fail(f"inventory route no longer exists in C++: {method} {path}")

    if not missing_in_inventory and not stale_in_inventory:
        checker.ok(f"REST node routes match source ({len(source_pairs)} routes)")

    expected_count = 55
    if len(routes) != expected_count:
        checker.fail(f"rest_node.json expected {expected_count} routes, found {len(routes)}")


def check_golden_refs(checker: Checker, owner: str, item: dict, golden_ids: set[str]) -> None:
    cases = item.get("golden_cases")
    if not isinstance(cases, list):
        checker.fail(f"{owner}: golden_cases must be an array")
        return
    for case_id in cases:
        if case_id not in golden_ids:
            checker.fail(f"{owner}: golden case '{case_id}' does not exist")


def check_ipc(checker: Checker, data: dict) -> None:
    golden_ids = golden_case_ids(checker)
    header = (ROOT / "include/tqsdk/ipc/frame.h").read_text(encoding="utf-8")
    match = re.search(r"enum class FrameType\s*:\s*uint8_t\s*\{(.*?)\};", header, re.S)
    if not match:
        checker.fail("FrameType enum not found in include/tqsdk/ipc/frame.h")
        return
    source_types = {
        name: int(value, 16)
        for name, value in re.findall(r"(\w+)\s*=\s*(0x[0-9A-Fa-f]+)\s*,", match.group(1))
    }
    inventory_types = {
        item.get("name"): item.get("code") for item in data.get("frame_types", [])
    }
    if source_types != inventory_types:
        missing = sorted(set(source_types) - set(inventory_types))
        extra = sorted(set(inventory_types) - set(source_types))
        changed = sorted(
            name
            for name in set(source_types) & set(inventory_types)
            if source_types[name] != inventory_types[name]
        )
        if missing:
            checker.fail(f"FrameType not frozen: {', '.join(missing)}")
        if extra:
            checker.fail(f"FrameType inventory has removed types: {', '.join(extra)}")
        if changed:
            checker.fail(f"FrameType codes changed: {', '.join(changed)}")
    else:
        checker.ok(f"IPC FrameType names/codes match source ({len(source_types)} types)")

    if len(source_types) != 21:
        checker.fail(f"expected 21 IPC frame types, source has {len(source_types)}")

    bodies = {item.get("name") for item in data.get("bodies", [])}
    for frame in data.get("frame_types", []):
        if frame.get("body") not in bodies:
            checker.fail(f"{frame.get('name')}: body {frame.get('body')} not described in bodies[]")
        check_golden_refs(checker, str(frame.get("name")), frame, golden_ids)

    services = {item.get("service") for item in data.get("services", [])}
    for required in ("auth", "metrics", "md_history"):
        if required not in services:
            checker.fail(f"IPC service '{required}' missing from inventory")
    # ctp_account only exists when CTP is compiled; it is nevertheless part of
    # the frozen wire contract and must stay documented.
    if "ctp_account" not in services:
        checker.fail("IPC service 'ctp_account' missing from inventory")


def check_ws(checker: Checker, data: dict) -> None:
    golden_ids = golden_case_ids(checker)
    header = (ROOT / "include/tqsdk/node/serve/ws_protocol.h").read_text(encoding="utf-8")
    structs = set(re.findall(r"struct\s+(Ws\w+)\b", header))
    messages = list(data.get("client_messages", [])) + list(data.get("server_messages", []))
    for message in messages:
        name = message.get("name", "<missing>")
        struct = message.get("type_struct", name)
        if struct not in structs:
            checker.fail(f"WS message struct '{struct}' not found in ws_protocol.h")
        discriminator = message.get("discriminator", {})
        field = discriminator.get("field")
        value = discriminator.get("value")
        if field not in {"op", "type"}:
            checker.fail(f"{name}: unexpected discriminator field {field!r}")
        if not isinstance(value, str) or f'"{value}"' not in header:
            checker.fail(f"{name}: discriminator value {value!r} not found in ws_protocol.h")
        check_golden_refs(checker, name, message, golden_ids)

    if len(data.get("client_messages", [])) != 3:
        checker.fail("expected 3 WS client messages")
    if len(data.get("server_messages", [])) != 7:
        checker.fail("expected 7 WS server messages")
    if not checker.errors:
        checker.ok(f"WS messages match source ({len(messages)} messages)")

    parse_errors = data.get("parse_errors", [])
    if not parse_errors:
        checker.fail("ws.json must include parse_errors")
    for item in parse_errors:
        needle = item.get("error_contains", "")
        if needle and needle not in header:
            checker.fail(f"WS parse error text not found in ws_protocol.h: {needle!r}")


def check_db(checker: Checker, data: dict) -> None:
    schema_files = sorted((ROOT / "sql").glob("**/schema.sql"))
    source_files = {relative(path) for path in schema_files}
    inventory_files = {
        item.get("schema_file") for item in data.get("databases", [])
    }
    missing = sorted(source_files - inventory_files)
    stale = sorted(inventory_files - source_files)
    for path in missing:
        checker.fail(f"SQL schema file not frozen: {path}")
    for path in stale:
        checker.fail(f"SQL schema file in inventory no longer exists: {path}")

    for database in data.get("databases", []):
        schema_file = database.get("schema_file")
        if not schema_file:
            continue
        path = ROOT / schema_file
        if not path.exists():
            continue
        sql = path.read_text(encoding="utf-8")
        source_tables = set(
            re.findall(r"CREATE TABLE IF NOT EXISTS\s+(\w+)", sql, re.IGNORECASE)
        )
        inventory_tables = {table.get("name") for table in database.get("tables", [])}
        for table in sorted(source_tables - inventory_tables):
            checker.fail(f"{schema_file}: table '{table}' not frozen")
        for table in sorted(inventory_tables - source_tables):
            checker.fail(f"{schema_file}: frozen table '{table}' no longer exists")
        for table in database.get("tables", []):
            if "columns" not in table or not table["columns"]:
                checker.fail(f"{schema_file}: table '{table.get('name')}' has no columns")
            for column in table.get("columns", []):
                if not column.get("name") or not column.get("type"):
                    checker.fail(
                        f"{schema_file}: table '{table.get('name')}' has a column without name/type"
                    )

    if not missing and not stale and not checker.errors:
        checker.ok(f"SQL schema files/tables match inventory ({len(source_files)} files)")


def check_config(checker: Checker, data: dict) -> None:
    sources = {
        "gw": [ROOT / "src/config/config_parser.cpp"],
        "node": [ROOT / "src/config/config_parser.cpp"],
        "archive": [ROOT / "src/archive/archive_config.cpp"],
    }
    for group in data.get("groups", []):
        gid = group.get("id")
        paths = sources.get(gid)
        if paths is None:
            checker.fail(f"config group '{gid}' has no source mapping in checker")
            continue
        text = "\n".join(path.read_text(encoding="utf-8") for path in paths)
        group_keys = group.get("keys", [])
        if not group_keys:
            checker.fail(f"config group '{gid}' has no keys")
            continue
        for key in group_keys:
            dotted = key.get("path", "")
            if not dotted:
                checker.fail(f"config group '{gid}' has a key without path")
                continue
            # Drop array markers and placeholder segments. The final literal
            # segment is what parsers pass to get_str/get_int/etc.
            cleaned = []
            for segment in dotted.replace("[]", "").split("."):
                if not segment or segment == "*" or segment.startswith("<"):
                    continue
                cleaned.append(segment)
            if not cleaned:
                checker.fail(f"config key '{dotted}' has no literal segment")
                continue
            leaf = cleaned[-1]
            if f'"{leaf}"' not in text:
                checker.fail(
                    f"config key '{dotted}' (leaf '{leaf}') not found in {gid} parser"
                )
        checker.ok(f"config group '{gid}' keys present in parser ({len(group_keys)} keys)")


def check_enums(checker: Checker, data: dict) -> None:
    header = "\n".join(
        (ROOT / path).read_text(encoding="utf-8")
        for path in (
            "include/tqsdk/base/types.h",
            "include/tqsdk/ipc/frame.h",
            "include/tqsdk/ipc/protocol.h",
        )
    )
    source_enums: dict[str, list[str]] = {}
    for name, body in re.findall(
        r"enum class (\w+)\s*(?::\s*\w+)?\s*\{(.*?)\};", header, re.S
    ):
        body = re.sub(r"//[^\n]*", "", body)
        body = re.sub(r"/\*.*?\*/", "", body, flags=re.S)
        values = []
        for raw in body.split(","):
            token = raw.strip().split("=")[0].strip()
            if token:
                values.append(token)
        source_enums[name] = values

    inventory_enums = (data.get("enums") or {}).get("values", {})
    for name, expected in inventory_enums.items():
        if name not in source_enums:
            checker.fail(f"serialization enum '{name}' not found in types.h")
            continue
        if source_enums[name] != expected:
            checker.fail(
                f"serialization enum '{name}' changed: source={source_enums[name]} inventory={expected}"
            )
    if not checker.errors:
        checker.ok(f"serialization enum spellings match source ({len(inventory_enums)} enums)")


def check_manifest(checker: Checker, manifest: dict) -> None:
    baseline = manifest.get("baseline", {})
    if baseline.get("git_tag") != "v0.5.1":
        checker.fail("manifest baseline.git_tag must be v0.5.1")
    if not re.fullmatch(r"[0-9a-f]{40}", baseline.get("git_commit", "")):
        checker.fail("manifest baseline.git_commit must be a full 40-char SHA")

    expected_counts = {
        "ipc": 21,
        "rest.node": 55,
        "rest.archive": 17,
        "ws": 10,
        "config": 3,
        "db": 5,
        "serialization": 1,
    }
    for surface in manifest.get("surfaces", []):
        sid = surface.get("id")
        path = INVENTORY / surface.get("path", "")
        if not path.exists():
            checker.fail(f"manifest surface '{sid}' points to missing {surface.get('path')}")
            continue
        data = json.loads(path.read_text(encoding="utf-8"))
        if sid == "ipc":
            actual = len(data.get("frame_types", []))
        elif sid.startswith("rest."):
            actual = len(data.get("routes", []))
        elif sid == "ws":
            actual = len(data.get("client_messages", [])) + len(data.get("server_messages", []))
        elif sid == "config":
            actual = len(data.get("groups", []))
        elif sid == "db":
            actual = len(data.get("databases", []))
        else:
            actual = 1
        if actual != surface.get("count"):
            checker.fail(
                f"manifest surface '{sid}' count {surface.get('count')} != actual {actual}"
            )
        if expected_counts.get(sid) not in (None, actual):
            checker.fail(
                f"manifest surface '{sid}' expected {expected_counts[sid]} but found {actual}"
            )
    if not checker.errors:
        checker.ok("manifest surface counts match inventory")

    golden_manifest = ROOT / manifest.get("golden_corpus", {}).get("manifest", "")
    if golden_manifest and golden_manifest.exists():
        golden = json.loads(golden_manifest.read_text(encoding="utf-8"))
        total_records = 0
        for case in golden.get("cases", []):
            path = ROOT / golden.get("root", "contracts/golden") / case.get("file", "")
            if not path.exists():
                checker.fail(f"golden case '{case.get('id')}' points to missing {relative(path)}")
                continue
            count = sum(1 for line in path.read_text(encoding="utf-8").splitlines() if line.strip())
            total_records += count
            if count != case.get("records"):
                checker.fail(
                    f"golden case '{case.get('id')}' declares {case.get('records')} records but {relative(path)} has {count}"
                )
        if not checker.errors:
            checker.ok(
                f"golden manifest files/counts match ({len(golden.get('cases', []))} files, {total_records} records)"
            )


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--root",
        type=Path,
        default=ROOT,
        help="repository root (defaults to the checkout containing this script)",
    )
    args = parser.parse_args()

    if args.root.resolve() != ROOT:
        globals()["ROOT"] = args.root.resolve()
        globals()["INVENTORY"] = ROOT / "contracts" / "inventory"

    checker = Checker()
    manifest = checker.load("manifest.json")
    rest_node = checker.load("rest_node.json")
    rest_archive = checker.load("rest_archive.json")
    ipc = checker.load("ipc.json")
    ws = checker.load("ws.json")
    config = checker.load("config.json")
    db = checker.load("db.json")
    serialization = checker.load("serialization.json")

    if checker.errors:
        for error in checker.errors:
            print(f"FAIL: {error}", file=sys.stderr)
        return 1

    check_manifest(checker, manifest)
    check_rest(checker, rest_node)
    check_ipc(checker, ipc)
    check_ws(checker, ws)
    check_db(checker, db)
    check_config(checker, config)
    check_enums(checker, serialization)

    if len(rest_archive.get("routes", [])) != 17:
        checker.fail("rest_archive.json expected 17 routes")
    elif not checker.errors:
        checker.ok("archive REST inventory count matches")

    for line in checker.checks:
        print(f"OK: {line}")
    if checker.errors:
        for error in checker.errors:
            print(f"FAIL: {error}", file=sys.stderr)
        return 1
    print(f"Contract inventory OK: {len(checker.checks)} checks passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
