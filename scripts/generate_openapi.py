#!/usr/bin/env python3
"""Generate the unified TQSDK OpenAPI 3.1 specification.

Sources:
  * contracts/inventory/rest_node.json   (frozen node public HTTP contracts)
  * contracts/inventory/ws.json          (WebSocket protocol contract)
  * contracts/inventory/ipc.json         (gateway IPC/internal service contract)
  * built-in admin / agent / archive endpoint definitions below

Outputs:
  * docs/openapi/tqsdk.openapi.json
  * docs/openapi/tqsdk.openapi.yaml

The node serves these same embedded files at /openapi.json, /openapi.yaml and
/docs so operators can inspect or import the current API contract without
copying files around.
"""

from __future__ import annotations

import json
import sys
from pathlib import Path
from typing import Any

ROOT = Path(__file__).resolve().parent.parent
OUT_DIR = ROOT / "docs" / "openapi"

SERVER_NODE = "http://127.0.0.1:18081"
SERVER_PROXY = "http://127.0.0.1:18085/api"
SERVER_ADMIN = "http://127.0.0.1:18084"
SERVER_ARCHIVE = "http://127.0.0.1:18093"
SERVER_AGENT_TLS = "https://127.0.0.1:18443"
SERVER_AGENT_UDS = "http://localhost"


def ref(name: str) -> dict[str, Any]:
    return {"$ref": f"#/components/schemas/{name}"}


def json_content(schema: dict[str, Any]) -> dict[str, Any]:
    return {"application/json": {"schema": schema}}


def response(description: str, schema: dict[str, Any] | None = None) -> dict[str, Any]:
    return {"description": description, "content": json_content(schema or ref("JsonObject"))}


def error_response(description: str) -> dict[str, Any]:
    return response(description, ref("GenericError"))


def inline_object(fields: list[str]) -> dict[str, Any]:
    props: dict[str, Any] = {}
    for raw in fields:
        name = raw.rstrip("?")
        props[name] = {"description": "See TQSDK wire contract inventory for exact scalar type."}
    return {
        "type": "object",
        "properties": props,
        "additionalProperties": True,
        "x-response-fields": fields,
    }


def merge_metrics_content(spec: dict[str, Any]) -> None:
    metrics = spec["paths"].get("/metrics", {})
    get = metrics.get("get")
    if get:
        get["summary"] = "Service metrics"
        get["description"] = (
            "Node public `/metrics` returns JSON IPC/WS/auth metrics. "
            "Admin `/admin/metrics`, archive `/metrics`, and agent `/metrics` return "
            "Prometheus text exposition format (content-type text/plain)."
        )
        get["servers"] = [
            {"url": SERVER_NODE, "description": "Node public API (JSON metrics)"},
            {"url": SERVER_ADMIN, "description": "Node admin API (Prometheus text)"},
            {"url": SERVER_ARCHIVE, "description": "Archive HTTP API (Prometheus text)"},
            {"url": SERVER_AGENT_TLS, "description": "Remote agent mTLS endpoint (Prometheus text)"},
            {"url": SERVER_AGENT_UDS, "description": "Local agent UDS endpoint (Prometheus text)"},
        ]
        get["responses"]["200"] = {
            "description": "Service metrics (JSON on node public; Prometheus text on admin/archive/agent)",
            "content": {
                "application/json": {"schema": ref("JsonObject")},
                "text/plain": {"schema": {"type": "string"}},
            },
        }
        get["x-service-variants"] = {
            "node_public": "application/json: ready/started/closed/md/td/ws/history_router/tick_fanout/kline_store/process",
            "node_admin": "text/plain Prometheus: tqsdk_node_*",
            "archive": "text/plain Prometheus: tqsdk_archive_*",
            "agent": "text/plain Prometheus: tqsdk_agent_*",
        }


def build_schemas() -> dict[str, Any]:
    scalar_num = {"type": ["number", "null"]}
    schemas: dict[str, Any] = {
        "JsonObject": {
            "type": "object",
            "additionalProperties": True,
            "description": "Arbitrary JSON object; exact fields are documented per operation.",
        },
        "GenericError": {
            "type": "object",
            "properties": {
                "ok": {"type": "boolean", "const": False},
                "error": {"type": "string"},
            },
            "required": ["error"],
            "additionalProperties": True,
        },
        "HealthResponse": {
            "type": "object",
            "properties": {
                "ok": {"type": "boolean"},
                "service": {"type": "string"},
                "package": {"type": "string"},
                "version": {"type": "string"},
                "uptime_ms": {"type": "integer"},
            },
            "required": ["ok"],
            "additionalProperties": True,
        },
        "ReadyState": {
            "type": "object",
            "properties": {
                "ready": {"type": "boolean"},
                "started": {"type": "boolean"},
                "closed": {"type": "boolean"},
                "md": {
                    "type": "object",
                    "properties": {
                        "connected": {"type": "boolean"},
                        "ready": {"type": "boolean"},
                        "present": {"type": "boolean"},
                    },
                    "additionalProperties": True,
                },
                "td": {
                    "type": "object",
                    "properties": {
                        "connected": {"type": "boolean"},
                        "ready": {"type": "boolean"},
                        "phase": {"type": "string"},
                        "expected_disconnect": {"type": "boolean"},
                    },
                    "additionalProperties": True,
                },
            },
            "additionalProperties": True,
        },
        "CatalogStatus": {
            "type": "object",
            "properties": {
                "loaded": {"type": "boolean"},
                "instruments": {"type": "integer"},
                "continuous_products": {"type": "integer"},
                "holidays": {"type": "integer"},
                "last_error": {"type": "string"},
            },
            "additionalProperties": True,
        },
        "Instrument": {
            "type": "object",
            "properties": {
                "instrument_id": {"type": "string"},
                "class": {"type": "string"},
                "exchange_id": {"type": "string"},
                "ins_id": {"type": "string"},
                "name": {"type": "string"},
                "product": {"type": "string"},
                "product_id": {"type": "string"},
                "product_name": {"type": "string"},
                "product_short_name": {"type": "string"},
                "underlying_symbol": {"type": "string"},
                "option_class": {"type": "string"},
                "strike_price": scalar_num,
                "last_price": scalar_num,
                "pre_volume": scalar_num,
                "open_interest": scalar_num,
                "volume_multiple": scalar_num,
                "price_tick": scalar_num,
                "price_decs": {"type": "integer"},
                "expire_datetime": scalar_num,
                "expired": {"type": "boolean"},
            },
            "required": ["instrument_id"],
            "additionalProperties": True,
        },
        "CatalogInstrumentList": {
            "type": "object",
            "properties": {
                "instruments": {"type": "array", "items": ref("Instrument")},
                "count": {"type": "integer"},
                "catalog": ref("CatalogStatus"),
            },
            "required": ["instruments", "count"],
        },
        "Quote": {
            "type": "object",
            "properties": {
                "instrument_id": {"type": "string"},
                "datetime": {"type": "string"},
                "last_price": scalar_num,
                "bid_price1": scalar_num,
                "ask_price1": scalar_num,
                "bid_volume1": scalar_num,
                "ask_volume1": scalar_num,
                "volume": scalar_num,
                "open_interest": scalar_num,
                "open": scalar_num,
                "highest": scalar_num,
                "lowest": scalar_num,
                "pre_close": scalar_num,
                "pre_settlement": scalar_num,
                "upper_limit": scalar_num,
                "lower_limit": scalar_num,
                "price_tick": scalar_num,
                "price_decs": scalar_num,
                "volume_multiple": scalar_num,
                "instrument_name": {"type": "string"},
            },
            "required": ["instrument_id"],
            "additionalProperties": True,
        },
        "KlineBar": {
            "type": "object",
            "properties": {
                "datetime": {"type": "integer", "format": "int64", "description": "Bar open time in Unix nanoseconds"},
                "open": {"type": "number"},
                "high": {"type": "number"},
                "low": {"type": "number"},
                "close": {"type": "number"},
                "volume": {"type": "number"},
                "open_oi": {"type": "number"},
                "close_oi": {"type": "number"},
            },
            "required": ["datetime", "open", "high", "low", "close", "volume"],
            "additionalProperties": True,
        },
        "KlineResponse": {
            "type": "object",
            "properties": {
                "symbol": {"type": "string"},
                "duration_ns": {"type": "integer", "format": "int64"},
                "bars": {"type": "array", "items": ref("KlineBar")},
                "has_more": {"type": "boolean"},
                "next_before": {"type": "integer", "format": "int64"},
                "source": {"type": "string", "enum": ["stream", "archive", "tq", "cache"]},
                "adjusted": {"type": "boolean"},
                "adjust": {"type": "string"},
                "limit": {"type": "integer"},
            },
            "required": ["symbol", "duration_ns", "bars"],
            "additionalProperties": True,
        },
        "AccountSnapshot": {
            "type": "object",
            "properties": {
                "available": scalar_num,
                "balance": scalar_num,
                "margin": scalar_num,
                "frozen_margin": scalar_num,
                "risk_ratio": scalar_num,
                "float_profit": scalar_num,
                "position_profit": scalar_num,
                "close_profit": scalar_num,
                "commission": scalar_num,
                "currency": {"type": "string"},
                "pre_balance": scalar_num,
                "static_balance": scalar_num,
                "deposit": scalar_num,
                "withdraw": scalar_num,
                "frozen_commission": scalar_num,
            },
            "additionalProperties": True,
        },
        "PositionSnapshot": {
            "type": "object",
            "properties": {
                "instrument_id": {"type": "string"},
                "exchange_id": {"type": "string"},
                "volume_long": scalar_num,
                "volume_short": scalar_num,
                "volume_long_today": scalar_num,
                "volume_short_today": scalar_num,
                "volume_long_his": scalar_num,
                "volume_short_his": scalar_num,
                "volume_long_frozen_today": scalar_num,
                "volume_short_frozen_today": scalar_num,
                "volume_long_frozen_his": scalar_num,
                "volume_short_frozen_his": scalar_num,
                "open_price_long": scalar_num,
                "open_price_short": scalar_num,
                "open_cost_long": scalar_num,
                "open_cost_short": scalar_num,
                "position_price_long": scalar_num,
                "position_price_short": scalar_num,
                "position_cost_long": scalar_num,
                "position_cost_short": scalar_num,
                "float_profit_long": scalar_num,
                "float_profit_short": scalar_num,
                "float_profit": scalar_num,
                "position_profit_long": scalar_num,
                "position_profit_short": scalar_num,
                "position_profit": scalar_num,
                "margin_long": scalar_num,
                "margin_short": scalar_num,
                "margin": scalar_num,
                "last_price": scalar_num,
                "volume_multiple": scalar_num,
                "price_decs": scalar_num,
                "instrument_name": {"type": "string"},
            },
            "required": ["instrument_id"],
            "additionalProperties": True,
        },
        "OrderSnapshot": {
            "type": "object",
            "properties": {
                "order_id": {"type": "string"},
                "exchange_order_id": {"type": "string"},
                "instrument_id": {"type": "string"},
                "exchange_id": {"type": "string"},
                "direction": {"type": "string", "enum": ["BUY", "SELL"]},
                "offset": {"type": "string"},
                "status": {"type": "string", "enum": ["ALIVE", "PARTTRADED", "FINISHED"]},
                "last_msg": {"type": "string"},
                "limit_price": scalar_num,
                "trade_price": scalar_num,
                "volume_orign": scalar_num,
                "volume_left": scalar_num,
                "min_volume": scalar_num,
                "price_type": {"type": "string"},
                "time_cond": {"type": "string"},
                "volume_cond": {"type": "string"},
                "advanced": {"type": "string"},
                "is_dead": {"type": "boolean"},
                "is_error": {"type": "boolean"},
                "insert_date_time": {"type": "integer", "format": "int64"},
            },
            "required": ["order_id"],
            "additionalProperties": True,
        },
        "TradeSnapshot": {
            "type": "object",
            "properties": {
                "trade_id": {"type": "string"},
                "order_id": {"type": "string"},
                "exchange_trade_id": {"type": "string"},
                "instrument_id": {"type": "string"},
                "exchange_id": {"type": "string"},
                "direction": {"type": "string", "enum": ["BUY", "SELL"]},
                "offset": {"type": "string"},
                "price": scalar_num,
                "volume": scalar_num,
                "commission": scalar_num,
                "trade_date_time": {"type": "integer", "format": "int64"},
            },
            "required": ["trade_id"],
            "additionalProperties": True,
        },
        "TradeData": {
            "type": "object",
            "properties": {
                "account": ref("AccountSnapshot"),
                "positions": {"type": "object", "additionalProperties": ref("PositionSnapshot")},
                "orders": {"type": "object", "additionalProperties": ref("OrderSnapshot")},
                "trades": {"type": "object", "additionalProperties": ref("TradeSnapshot")},
            },
            "additionalProperties": True,
        },
        "TradingSnapshot": {
            "allOf": [ref("TradeData")],
            "type": "object",
        },
        "PortfolioResponse": {
            "type": "object",
            "properties": {
                "accounts": {"type": "object", "additionalProperties": True},
                "positions": {"type": "array", "items": {"type": "object", "additionalProperties": True}},
                "totals": {
                    "type": "object",
                    "properties": {
                        "balance": {"type": "number"},
                        "available": {"type": "number"},
                        "margin": {"type": "number"},
                        "float_profit": {"type": "number"},
                    },
                    "additionalProperties": True,
                },
            },
            "additionalProperties": True,
        },
        "OptionProductsResponse": {
            "type": "object",
            "properties": {
                "products": {"type": "array", "items": ref("OptionProduct")},
                "catalog": ref("CatalogStatus"),
            },
            "additionalProperties": True,
        },
        "OptionProduct": {
            "type": "object",
            "properties": {
                "exchange": {"type": "string"},
                "exchange_id": {"type": "string"},
                "product": {"type": "string"},
                "product_name": {"type": "string"},
                "underlying_symbol": {"type": "string"},
                "expire_datetime": {"type": "number"},
                "expiries": {"type": "array", "items": {"type": "number"}},
                "calls": {"type": "integer"},
                "puts": {"type": "integer"},
            },
            "additionalProperties": True,
        },
        "OptionChainItem": {
            "type": "object",
            "properties": {
                "instrument_id": {"type": "string"},
                "name": {"type": "string"},
                "exchange_id": {"type": "string"},
                "strike_price": {"type": "number"},
                "option_class": {"type": "string", "enum": ["CALL", "PUT"]},
                "volume_multiple": {"type": "number"},
                "price_tick": {"type": "number"},
                "price_decs": {"type": "integer"},
                "last_price": {"type": "number"},
                "expire_datetime": {"type": "number"},
                "quote": ref("Quote"),
            },
            "additionalProperties": True,
        },
        "OptionChain": {
            "type": "object",
            "properties": {
                "underlying": {"type": "string"},
                "underlying_contract": ref("Instrument"),
                "underlying_quote": ref("Quote"),
                "expire_datetime": {"type": "number"},
                "calls": {"type": "array", "items": ref("OptionChainItem")},
                "puts": {"type": "array", "items": ref("OptionChainItem")},
            },
            "additionalProperties": True,
        },
        "OptionGreeks": {
            "type": "object",
            "properties": {
                "delta": {"type": "number"},
                "gamma": {"type": "number"},
                "vega": {"type": "number"},
                "theta": {"type": "number"},
                "rho": {"type": "number"},
            },
            "additionalProperties": True,
        },
        "OptionAnalyticsRow": {
            "type": "object",
            "properties": {
                "instrument_id": {"type": "string"},
                "right": {"type": "string", "enum": ["CALL", "PUT"]},
                "strike": {"type": "number"},
                "time_to_expiry": {"type": "number"},
                "market_price": scalar_num,
                "implied_volatility": scalar_num,
                "price": {"type": "number"},
                "intrinsic": {"type": "number"},
                "time_value": {"type": "number"},
                "greeks": ref("OptionGreeks"),
            },
            "additionalProperties": True,
        },
        "OptionAnalytics": {
            "type": "object",
            "properties": {
                "underlying": {"type": "string"},
                "spot": {"type": "number"},
                "model": {"type": "string", "enum": ["european", "american"]},
                "steps": {"type": "integer"},
                "vol": {"type": "number"},
                "atm_strike": {"type": "number"},
                "rows": {"type": "array", "items": ref("OptionAnalyticsRow")},
            },
            "additionalProperties": True,
        },
        "OptionSurfaceRow": {
            "type": "object",
            "properties": {
                "instrument_id": {"type": "string"},
                "right": {"type": "string", "enum": ["CALL", "PUT"]},
                "strike": {"type": "number"},
                "market_price": scalar_num,
                "implied_volatility": scalar_num,
                "price": {"type": "number"},
                "greeks": ref("OptionGreeks"),
            },
            "additionalProperties": True,
        },
        "OptionSurfaceExpiry": {
            "type": "object",
            "properties": {
                "expire_datetime": {"type": "number"},
                "time_to_expiry": {"type": "number"},
                "atm_strike": {"type": "number"},
                "rows": {"type": "array", "items": ref("OptionSurfaceRow")},
            },
            "additionalProperties": True,
        },
        "OptionSurface": {
            "type": "object",
            "properties": {
                "underlying": {"type": "string"},
                "spot": {"type": "number"},
                "rate": {"type": "number"},
                "dividend": {"type": "number"},
                "model": {"type": "string", "enum": ["european", "american"]},
                "steps": {"type": "integer"},
                "expiries": {"type": "array", "items": ref("OptionSurfaceExpiry")},
            },
            "additionalProperties": True,
        },
        "InsertOrderRequest": {
            "type": "object",
            "properties": {
                "instrument_id": {"type": "string", "description": "Contract, e.g. SHFE.rb2701"},
                "exchange_id": {"type": "string", "description": "Optional; derived from instrument_id when omitted"},
                "direction": {"type": "string", "enum": ["BUY", "SELL"], "default": "BUY"},
                "offset": {
                    "type": "string",
                    "enum": ["OPEN", "CLOSE", "CLOSETODAY", "CLOSEYESTERDAY"],
                    "default": "OPEN",
                },
                "price_type": {
                    "type": "string",
                    "enum": ["LIMIT", "ANY", "BEST", "FIVELEVEL"],
                    "default": "LIMIT",
                },
                "limit_price": {"type": ["number", "null"]},
                "time_cond": {
                    "type": "string",
                    "enum": ["GFD", "IOC", "GFS", "GTD", "GTC", "GFA", "FOK"],
                    "default": "GFD",
                },
                "volume_cond": {"type": "string", "enum": ["ANY", "MIN", "ALL"], "default": "ANY"},
                "advanced": {"type": "string", "enum": ["NONE", "FAK", "FOK"], "default": "NONE"},
                "offset_leg2": {"type": "string"},
                "volume": {"type": "integer", "minimum": 0},
                "min_volume": {"type": "integer", "minimum": 0, "default": 0},
            },
            "required": ["instrument_id", "direction", "volume"],
            "additionalProperties": True,
        },
        "FlattenRequest": {
            "type": "object",
            "properties": {"symbol": {"type": "string", "description": "Optional symbol; empty flattens all"}},
            "additionalProperties": True,
        },
        "RollPositionRequest": {
            "type": "object",
            "properties": {
                "from_symbol": {"type": "string"},
                "to_symbol": {"type": "string"},
                "volume": {"type": "integer"},
            },
            "required": ["from_symbol", "to_symbol", "volume"],
        },
        "ReversePositionRequest": {
            "type": "object",
            "properties": {"symbol": {"type": "string"}},
            "required": ["symbol"],
        },
        "TargetTaskRequest": {
            "type": "object",
            "properties": {
                "symbol": {"type": "string"},
                "target_volume": {"type": "integer", "description": "Signed target position (+ long, - short)"},
                "mode": {"type": "string", "enum": ["ACTIVE", "PASSIVE", "CUSTOM"]},
                "max_volume": {"type": "integer"},
            },
            "required": ["symbol", "target_volume"],
        },
        "OrderTaskRequest": {
            "type": "object",
            "properties": {"order": ref("InsertOrderRequest")},
            "required": ["order"],
        },
        "AlgoTaskRequest": {
            "type": "object",
            "properties": {
                "order": ref("InsertOrderRequest"),
                "algo": {"type": "string", "enum": ["ICEBERG", "ENHANCED_ICEBERG", "TWAP"], "default": "ICEBERG"},
                "price_mode": {"type": "string", "enum": ["ACTIVE", "PASSIVE"], "default": "PASSIVE"},
                "display_volume": {"type": "integer"},
                "levels": {"type": "integer"},
                "duration_sec": {"type": "integer"},
                "interval_sec": {"type": "integer"},
                "price_offset_ticks": {"type": "number"},
                "max_children": {"type": "integer"},
            },
            "required": ["order"],
        },
        "RiskRuleSpec": {
            "type": "object",
            "properties": {
                "type": {
                    "type": "string",
                    "enum": ["OPEN_COUNT_LIMIT", "OPEN_VOLUME_LIMIT", "ORDER_RATE_LIMIT"],
                },
                "limit": {"type": "integer"},
                "symbols": {"type": "array", "items": {"type": "string"}},
                "window_ms": {"type": "integer"},
            },
            "additionalProperties": True,
        },
        "SettlementConfirmRequest": {
            "type": "object",
            "properties": {"trading_day": {"type": "string"}},
            "additionalProperties": True,
        },
        "BankBalanceRequest": {
            "type": "object",
            "properties": {
                "bank_id": {"type": "string"},
                "bank_branch_id": {"type": "string"},
                "bank_account": {"type": "string"},
                "bank_password": {"type": "string"},
                "id_card_type": {"type": "string"},
                "id_card_no": {"type": "string"},
                "customer_name": {"type": "string"},
                "currency_id": {"type": "string"},
            },
            "additionalProperties": True,
        },
        "TransferRequest": {
            "type": "object",
            "properties": {
                "direction": {"type": "string", "enum": ["bank_to_future", "future_to_bank"]},
                "bank_id": {"type": "string"},
                "bank_branch_id": {"type": "string"},
                "bank_account": {"type": "string"},
                "bank_password": {"type": "string"},
                "amount": {"type": "number"},
                "customer_name": {"type": "string"},
                "id_card_type": {"type": "string"},
                "id_card_no": {"type": "string"},
                "currency_id": {"type": "string"},
                "idempotency_key": {"type": "string"},
            },
            "required": ["direction", "amount", "idempotency_key"],
            "additionalProperties": True,
        },
        "DynamicAccountRequest": {
            "type": "object",
            "properties": {
                "id": {"type": "string"},
                "label": {"type": "string"},
                "ipc": {"type": "object", "additionalProperties": True},
            },
            "required": ["id"],
            "additionalProperties": True,
        },
        "CommandAck": {
            "type": "object",
            "properties": {
                "success": {"type": "boolean"},
                "order_id": {"type": "string"},
                "error": {"type": "string"},
            },
            "required": ["success"],
            "additionalProperties": True,
        },
        "BatchResult": {
            "type": "object",
            "properties": {
                "success": {"type": "boolean"},
                "order_ids": {"type": "array", "items": {"type": "string"}},
                "errors": {"type": "array", "items": {"type": "string"}},
            },
            "required": ["success"],
            "additionalProperties": True,
        },
        "AccountsResponse": {
            "type": "object",
            "properties": {
                "default": {"type": "string"},
                "accounts": {
                    "type": "array",
                    "items": {
                        "type": "object",
                        "properties": {
                            "account_id": {"type": "string"},
                            "ready": {"type": "boolean"},
                            "active": {"type": "boolean"},
                            "primary": {"type": "boolean"},
                            "td_gateway": {"type": "string"},
                            "md_gateway": {"type": "string"},
                        },
                        "additionalProperties": True,
                    },
                },
            },
            "additionalProperties": True,
        },
        "PreInsertResponse": {
            "type": "array",
            "description": "v0.5.1 compatibility shape: a single-element array containing PreInsertCheck.",
            "items": ref("PreInsertCheck"),
        },
        "PreInsertCheck": {
            "type": "object",
            "properties": {
                "ok": {"type": "boolean"},
                "error": {"type": "string"},
                "price": scalar_num,
                "margin_per_lot": scalar_num,
                "margin": scalar_num,
                "commission": scalar_num,
                "available": scalar_num,
                "max_volume": {"type": "integer"},
            },
            "additionalProperties": True,
        },
        "QuotesResponse": {
            "type": "object",
            "properties": {"quotes": {"type": "object", "additionalProperties": ref("Quote")}},
            "additionalProperties": True,
        },
        "OrdersResponse": {
            "type": "object",
            "properties": {"orders": {"type": "object", "additionalProperties": ref("OrderSnapshot")}},
            "additionalProperties": True,
        },
        "TradesResponse": {
            "type": "object",
            "properties": {"trades": {"type": "object", "additionalProperties": ref("TradeSnapshot")}},
            "additionalProperties": True,
        },
        "PositionsResponse": {
            "type": "object",
            "properties": {"positions": {"type": "object", "additionalProperties": ref("PositionSnapshot")}},
            "additionalProperties": True,
        },
        "ClientTlsConfig": {
            "type": "object",
            "properties": {
                "ca_file": {"type": "string"},
                "cert_file": {"type": "string"},
                "key_file": {"type": "string"},
                "server_name": {"type": "string"},
                "verify_peer": {"type": "boolean"},
                "require_client_cert": {"type": "boolean"},
            },
            "additionalProperties": True,
        },
        "HostUpsertRequest": {
            "type": "object",
            "properties": {
                "id": {"type": "string"},
                "socket": {"type": "string", "description": "Local UDS path"},
                "url": {"type": "string", "description": "Remote agent HTTPS URL"},
                "token": {"type": "string"},
                "agent_tls": ref("ClientTlsConfig"),
                "gateway_tls": ref("ClientTlsConfig"),
            },
            "required": ["id"],
            "additionalProperties": True,
        },
        "ManagedGatewaySpec": {
            "type": "object",
            "description": "Gateway spec sent to an agent. CTP credentials are only stored by the agent.",
            "properties": {
                "id": {"type": "string"},
                "role": {"type": "string", "enum": ["md", "td"]},
                "md_kind": {"type": "string", "enum": ["none", "tq", "mock"]},
                "td_kind": {"type": "string", "enum": ["none", "ctp", "sim"]},
                "controller_id": {"type": "string"},
                "tq_md": {"type": "object", "additionalProperties": True},
                "mock_md": {"type": "object", "additionalProperties": True},
                "ctp": {
                    "type": "object",
                    "properties": {
                        "md_front": {"type": "string"},
                        "td_front": {"type": "string"},
                        "broker_id": {"type": "string"},
                        "user_id": {"type": "string"},
                        "password": {"type": "string", "writeOnly": True},
                        "auth_code": {"type": "string", "writeOnly": True},
                        "app_id": {"type": "string"},
                        "order_interval_ms": {"type": "integer"},
                    },
                    "additionalProperties": True,
                },
                "sim_td": {
                    "type": "object",
                    "properties": {
                        "initial_balance": {"type": "number"},
                        "specs": {"type": "object", "additionalProperties": True},
                        "last_prices": {"type": "object", "additionalProperties": {"type": "number"}},
                    },
                    "additionalProperties": True,
                },
                "ipc": {
                    "type": "object",
                    "properties": {
                        "transport": {"type": "string", "enum": ["uds", "tcp"]},
                        "socket": {"type": "string"},
                        "tcp_host": {"type": "string"},
                        "tcp_port": {"type": "integer"},
                        "advertise_host": {"type": "string"},
                        "encoding": {"type": "string"},
                        "tls": {"type": "object", "additionalProperties": True},
                    },
                    "additionalProperties": True,
                },
            },
            "required": ["id", "role"],
            "additionalProperties": True,
        },
        "GatewayUpsertRequest": {
            "description": "Discriminated by `mode`: managed requires host+spec; external requires id+role+endpoint.",
            "oneOf": [
                {
                    "type": "object",
                    "properties": {
                        "mode": {"type": "string", "const": "managed"},
                        "host": {"type": "string"},
                        "spec": ref("ManagedGatewaySpec"),
                    },
                    "required": ["mode", "host", "spec"],
                },
                {
                    "type": "object",
                    "properties": {
                        "mode": {"type": "string", "const": "external"},
                        "id": {"type": "string"},
                        "host": {"type": "string"},
                        "role": {"type": "string", "enum": ["md", "td"]},
                        "endpoint": {"type": "string", "description": "tcp://host:port or unix socket path"},
                        "data_tls": ref("ClientTlsConfig"),
                        "gateway_kind": {"type": "string"},
                    },
                    "required": ["mode", "id", "role", "endpoint"],
                },
            ],
        },
        "AccountCreateRequest": {
            "type": "object",
            "properties": {
                "id": {"type": "string"},
                "td_gateway": {"type": "string"},
                "md_gateway": {"type": "string"},
                "label": {"type": "string"},
                "gateway": ref("GatewayUpsertRequest"),
            },
            "required": ["id"],
            "additionalProperties": True,
        },
        "SharedMdRequest": {"type": "object", "properties": {"gateway": {"type": "string"}}, "required": ["gateway"]},
        "JobSubmitRequest": {
            "type": "object",
            "properties": {
                "kind": {"type": "string", "enum": ["backfill", "update", "derive", "compact_ticks", "import"]},
                "params": {"type": "object", "additionalProperties": True},
            },
            "required": ["kind"],
        },
        "TickIngestRequest": {
            "type": "object",
            "description": "Either {ticks:[...]} or a single tick object accepted by /v1/ticks/ingest.",
            "additionalProperties": True,
        },
    }
    return schemas


PARAM_SPECS: dict[str, dict[str, Any]] = {
    "account": {"type": "string", "description": "Account id; defaults to primary/default when unambiguous."},
    "trading_day": {"type": "string", "description": "Trading day YYYYMMDD; empty means current."},
    "symbol": {"type": "string", "description": "Instrument id, e.g. SHFE.rb2701."},
    "symbols": {"type": "string", "description": "Comma-separated instrument ids."},
    "duration_ns": {"type": "integer", "format": "int64", "description": "Kline period in nanoseconds."},
    "limit": {"type": "integer", "minimum": 1, "description": "Maximum number of rows."},
    "offset": {"type": "integer", "minimum": 0, "description": "Pagination offset."},
    "before": {"type": "integer", "format": "int64", "description": "Return bars before this Unix-ns timestamp."},
    "before_ns": {"type": "integer", "format": "int64", "description": "Return bars before this Unix-ns timestamp."},
    "start_ns": {"type": "integer", "format": "int64", "description": "Range start Unix nanoseconds."},
    "end_ns": {"type": "integer", "format": "int64", "description": "Range end Unix nanoseconds."},
    "width": {"type": "integer", "minimum": 1, "description": "Live stream view width in bars."},
    "adjust": {"type": "string", "enum": ["none", "forward", "back"], "description": "Price adjustment mode."},
    "classes": {"type": "string", "description": "Comma-separated instrument classes (FUTURE, FUTURE_OPTION, OPTION)."},
    "exchange": {"type": "string", "description": "Exchange id, e.g. SHFE/DCE/CZCE/CFFEX/INE/GFEX."},
    "product": {"type": "string", "description": "Product id, e.g. rb, m, CF."},
    "q": {"type": "string", "description": "Fuzzy code/name/product search string."},
    "underlying": {"type": "string", "description": "Underlying symbol filter."},
    "include_expired": {"type": "boolean", "description": "Include expired instruments when supported."},
    "spot": {"type": "number", "description": "Override underlying spot price."},
    "rate": {"type": "number", "description": "Risk-free rate (default 0.02)."},
    "dividend": {"type": "number", "description": "Dividend yield (default 0)."},
    "vol": {"type": "number", "description": "Fallback volatility (default 0.2)."},
    "window": {"type": "integer", "description": "Historical volatility window in bars."},
    "model": {"type": "string", "enum": ["european", "american"], "description": "Pricing model."},
    "steps": {"type": "integer", "description": "CRR tree steps for American model."},
    "source": {"type": "string", "description": "Tick source selection."},
    "bank_id": {"type": "string", "description": "Bank id for registration/serial queries."},
    "encoding": {"type": "string", "enum": ["json", "msgpack"], "description": "WebSocket wire encoding."},
    "force": {"type": "boolean", "description": "Force delete even when referenced/active."},
    "keep": {"type": "integer", "minimum": 0, "description": "Number of recent backups to retain."},
    "id": {"type": "string", "description": "Resource id."},
    "instruments": {"type": "string"},
    "instrument_id": {"type": "string", "description": "Instrument id."},
    "underlying": {"type": "string", "description": "Underlying symbol."},
}


def parameter(name: str, location: str, required: bool = False) -> dict[str, Any]:
    if location == "path":
        spec = PARAM_SPECS.get(name, {"type": "string"})
        return {"name": name, "in": "path", "required": True, "schema": spec}
    spec = PARAM_SPECS.get(name.capitalize(), PARAM_SPECS.get(name, {"type": "string"}))
    return {"name": name, "in": location, "required": required, "schema": spec}


def infer_body_schema(name: str | None, fields: list[str] | None) -> dict[str, Any]:
    mapping = {
        "InsertOrderReq": "InsertOrderRequest",
        "InsertOrderRequest": "InsertOrderRequest",
        "FlattenRequest": "FlattenRequest",
        "RollPositionRequest": "RollPositionRequest",
        "ReversePositionRequest": "ReversePositionRequest",
        "TargetTaskRequest": "TargetTaskRequest",
        "OrderTaskRequest": "OrderTaskRequest",
        "AlgoTaskRequest": "AlgoTaskRequest",
        "RiskRuleSpec": "RiskRuleSpec",
        "SettlementConfirmRequest": "SettlementConfirmRequest",
        "BankBalanceRequest": "BankBalanceRequest",
        "TransferRequest": "TransferRequest",
        "DynamicAccountRequest": "DynamicAccountRequest",
        "RiskRuleRequest": "RiskRuleSpec",
    }
    if name and name in mapping:
        return ref(mapping[name])
    if fields:
        props: dict[str, Any] = {}
        for field in fields:
            if field in ("volume", "min_volume", "target_volume", "max_volume", "levels", "duration_sec", "interval_sec", "max_children", "limit", "window_ms"):
                props[field] = {"type": "integer"}
            elif field in ("limit_price", "amount", "price_offset_ticks"):
                props[field] = {"type": "number"}
            else:
                props[field] = {"type": "string"}
        return {"type": "object", "properties": props, "additionalProperties": True}
    return ref("JsonObject")


NODE_TAGS = {
    "system": "System/health",
    "accounts": "Accounts & portfolio",
    "catalog": "Catalog & options data",
    "market": "Quotes, ticks & K-lines",
    "trading": "Trading & orders",
    "tasks": "Tasks, algos & risk",
    "transfer": "Settlement & bank transfer",
    "websocket": "WebSocket stream",
    "admin": "Node admin API",
    "agent": "Gateway agent API",
    "archive": "Archive daemon API",
    "docs": "OpenAPI docs",
}


def tag_for_node(method: str, path: str) -> str:
    if path in ("/healthz", "/readyz", "/metrics", "/capabilities"):
        return "system"
    if path in ("/openapi.json", "/openapi.yaml", "/docs"):
        return "docs"
    if path == "/stream" or path.startswith("/stream"):
        return "websocket"
    if path.startswith("/catalog") or path.startswith("/option/") or path.startswith("/kline"):
        return "catalog" if path.startswith("/catalog") or path.startswith("/option/") else "market"
    if path.startswith("/quote") or path.startswith("/ticks") or path.endswith("/ticks") or path.startswith("/kline-cache") or path.startswith("/tick-cache"):
        return "market"
    if path.startswith("/task") or path in ("/tasks", "/algo", "/algos") or path.startswith("/algo/") or path.startswith("/risk/"):
        return "tasks"
    if path.startswith("/settlement") or path.startswith("/transfer"):
        return "transfer"
    if path in ("/accounts", "/portfolio", "/holiday/status", "/trading-status") or path.startswith("/accounts/"):
        return "accounts"
    return "trading"


NODE_RESPONSE_SCHEMAS = {
    "healthz": "HealthResponse",
    "readyz": "ReadyState",
    "capabilities": "JsonObject",
    "accounts": "AccountsResponse",
    "portfolio": "PortfolioResponse",
    "catalog_status": "CatalogStatus",
    "catalog_instruments": "CatalogInstrumentList",
    "catalog_instrument": "Instrument",
    "option_products": "OptionProductsResponse",
    "option_chain": "OptionChain",
    "option_analytics": "OptionAnalytics",
    "option_surface": "OptionSurface",
    "quote": "Quote",
    "quotes": "QuotesResponse",
    "assets": None,
    "kline": "KlineResponse",
    "account": "AccountSnapshot",
    "orders": "OrdersResponse",
    "trades": "TradesResponse",
    "positions": "PositionsResponse",
    "trading_snapshot": "TradingSnapshot",
    "insert_order": "CommandAck",
    "pre_insert_order": "PreInsertResponse",
    "cancel_all_orders": "BatchResult",
    "flatten_positions": "BatchResult",
    "roll_position": "BatchResult",
    "reverse_position": "BatchResult",
}


def build_node_public(paths: dict[str, Any], inventory: dict[str, Any], schemas: dict[str, Any]) -> None:
    seen_ops: dict[str, int] = {}
    for route in inventory["routes"]:
        method = route["method"].lower()
        path = route["path"]
        handler = route.get("handler", "")
        if path == "/stream" and method == "get":
            op = {
                "tags": ["websocket"],
                "summary": "WebSocket market/trading stream",
                "operationId": "node_stream",
                "description": (
                    "Upgrade to the node WebSocket stream (protocol 1). Messages are UTF-8 JSON "
                    "or MessagePack depending on `encoding`/`serve.ws.binary`. Full client/server "
                    "message contract is in `x-tqsdk-websocket`."
                ),
                "servers": [
                    {"url": SERVER_NODE, "description": "Node public API"},
                    {"url": SERVER_PROXY, "description": "Web console proxy (/api/stream)"},
                ],
                "parameters": [
                    parameter("account", "query", False),
                    parameter("encoding", "query", False),
                ],
                "responses": {
                    "101": {"description": "Switching Protocols: WebSocket connection established"},
                    "404": error_response("Unknown account before upgrade"),
                    "426": error_response("Upgrade required / non-WebSocket request"),
                },
                "x-tqsdk-websocket": {"ref": "#/x-tqsdk-websocket"},
            }
            paths.setdefault("/stream", {})[method] = op
            continue

        req = route.get("request", {})
        op_id = f"node_{handler}_{method}"
        if op_id in seen_ops:
            seen_ops[op_id] += 1
            op_id = f"{op_id}_{seen_ops[op_id]}"
        else:
            seen_ops[op_id] = 1

        params: list[dict[str, Any]] = []
        for name in req.get("path_params", []) or []:
            params.append(parameter(name, "path", True))
        for name in req.get("query", []) or []:
            params.append(parameter(name, "query", False))

        op: dict[str, Any] = {
            "tags": [tag_for_node(method, path)],
            "summary": handler.replace("_", " ").strip().title() or f"{method.upper()} {path}",
            "operationId": op_id,
            "parameters": params,
        }
        if route.get("account_scope"):
            op["description"] = (
                "Account-scoped endpoint; pass `account=<id>` when multiple accounts are configured. "
                + str(route.get("side_effects", "")).replace("_", " ")
            ).strip()
        else:
            note = route.get("response", {}).get("note")
            if note:
                op["description"] = str(note)
        op["x-contract-id"] = route.get("id")
        op["x-handler"] = handler
        op["x-account-scope"] = bool(route.get("account_scope"))
        op["x-side-effects"] = route.get("side_effects", "none")
        if route.get("golden_cases"):
            op["x-golden-cases"] = route["golden_cases"]

        if req.get("body") is not None or req.get("body_fields"):
            op["requestBody"] = {
                "required": True,
                "content": json_content(infer_body_schema(req.get("body"), req.get("body_fields"))),
            }
        responses: dict[str, Any] = {}
        statuses = route.get("response", {}).get("status") or ["200"]
        response_fields = route.get("response", {}).get("top_level") or route.get("response", {}).get("top_level_on_non_upgrade") or []
        if "200" in statuses or statuses == ["200"]:
            mapped = NODE_RESPONSE_SCHEMAS.get(handler)
            schema = ref(mapped) if mapped else inline_object(response_fields)
            responses["200"] = response(f"{route['id']} response ({method.upper()} {path})", schema)
        for status in statuses:
            if status == "200":
                continue
            if status == "101":
                responses[status] = {"description": "Switching Protocols: WebSocket connection established"}
            elif status.startswith("4") or status.startswith("5"):
                responses[status] = error_response(f"Error ({status})")
        if not responses:
            responses["200"] = response("OK", ref("JsonObject"))
        op["responses"] = responses
        paths.setdefault(path, {})[method] = op

    # Add routes that are served by Rust but are newer than/complementary to the frozen inventory.
    manual_node: list[dict[str, Any]] = [
        {
            "method": "get",
            "path": "/capabilities",
            "op": {
                "tags": ["system"],
                "summary": "Feature capabilities",
                "operationId": "node_capabilities",
                "description": "Returns supported feature flags and API capabilities for client feature detection.",
                "responses": {"200": response("Capability flags", ref("JsonObject"))},
            },
        },
        {
            "method": "get",
            "path": "/openapi.json",
            "op": {
                "tags": ["docs"],
                "summary": "OpenAPI 3.1 specification (JSON)",
                "operationId": "node_openapi_json",
                "description": "Serves the machine-readable unified OpenAPI contract embedded in the node binary.",
                "responses": {
                    "200": {
                        "description": "OpenAPI document",
                        "content": {"application/json": {"schema": {"type": "object", "additionalProperties": True}}},
                    }
                },
            },
        },
        {
            "method": "get",
            "path": "/openapi.yaml",
            "op": {
                "tags": ["docs"],
                "summary": "OpenAPI 3.1 specification (YAML)",
                "operationId": "node_openapi_yaml",
                "responses": {
                    "200": {
                        "description": "OpenAPI document",
                        "content": {"application/yaml": {"schema": {"type": "string"}}},
                    }
                },
            },
        },
        {
            "method": "get",
            "path": "/docs",
            "op": {
                "tags": ["docs"],
                "summary": "Interactive API documentation (Swagger UI)",
                "operationId": "node_docs",
                "description": "HTML documentation viewer loading `/openapi.json`; useful for browsing and Try-it-out debugging.",
                "responses": {
                    "200": {
                        "description": "HTML documentation",
                        "content": {"text/html": {"schema": {"type": "string"}}},
                    }
                },
            },
        },
    ]
    for item in manual_node:
        path = item["path"]
        method = item["method"]
        if method in paths.get(path, {}):
            continue
        op = item["op"]
        op.setdefault("x-side-effects", "none")
        op.setdefault("x-account-scope", False)
        paths.setdefault(path, {})[method] = op


def admin_op(
    method: str,
    path: str,
    summary: str,
    operation_id: str,
    *,
    description: str = "",
    params: list[dict[str, Any]] | None = None,
    body: dict[str, Any] | None = None,
    ok_schema: dict[str, Any] | None = None,
    ok_content: dict[str, Any] | None = None,
    responses_extra: dict[str, Any] | None = None,
    security: list[dict[str, list[str]]] | None = None,
) -> tuple[str, str, dict[str, Any]]:
    op: dict[str, Any] = {
        "tags": ["admin"],
        "summary": summary,
        "operationId": operation_id,
        "description": description,
        "servers": [{"url": SERVER_ADMIN, "description": "Node admin API"}],
        "security": security or [{"adminTokenHeader": []}, {"bearerAuth": []}],
        "parameters": params or [],
    }
    if body is not None:
        op["requestBody"] = {"required": True, "content": json_content(body)}
    responses: dict[str, Any] = {}
    if ok_content is not None:
        responses["200"] = {"description": "OK", "content": ok_content}
    else:
        responses["200"] = response("OK", ok_schema or ref("JsonObject"))
    responses["400"] = error_response("Bad request")
    responses["401"] = error_response("Unauthorized")
    responses["404"] = error_response("Not found")
    responses["500"] = error_response("Internal error")
    if responses_extra:
        responses.update(responses_extra)
    op["responses"] = responses
    return path, method, op


def build_admin(admin_paths: dict[str, Any]) -> None:
    def add(method: str, path: str, summary: str, operation_id: str, **kwargs: Any) -> None:
        p, m, op = admin_op(method, path, summary, operation_id, **kwargs)
        admin_paths.setdefault(p, {})[m] = op

    add("get", "/admin/status", "Manager status", "admin_status", description="Combined hosts/gateways/accounts/runtime/catalog status.")
    add("get", "/admin/audit", "Recent admin audit entries", "admin_audit", params=[parameter("limit", "query")], description="Returns up to `limit` recent audit records (default 100, clamped 1..1000).")
    add("get", "/admin/metrics", "Node admin Prometheus metrics", "admin_metrics", description="Prometheus text exposition metrics (`tqsdk_node_*`).", ok_content={"text/plain": {"schema": {"type": "string"}}})
    add("get", "/admin/hosts", "List agent hosts", "admin_hosts_list")
    add("post", "/admin/hosts", "Add or update agent host", "admin_hosts_upsert", body=ref("HostUpsertRequest"))
    add("delete", "/admin/hosts/{id}", "Delete agent host", "admin_hosts_delete", params=[parameter("id", "path", True)])
    add("get", "/admin/gateways", "List gateways", "admin_gateways_list")
    add("post", "/admin/gateways", "Create or update gateway", "admin_gateways_upsert", body=ref("GatewayUpsertRequest"))
    add("get", "/admin/gateways/{id}", "Get gateway", "admin_gateway_get", params=[parameter("id", "path", True)])
    add("put", "/admin/gateways/{id}", "Replace gateway", "admin_gateway_put", params=[parameter("id", "path", True)], body=ref("GatewayUpsertRequest"))
    add("delete", "/admin/gateways/{id}", "Delete gateway", "admin_gateway_delete", params=[parameter("id", "path", True), parameter("force", "query")])
    add("post", "/admin/gateways/{id}/restart", "Restart gateway", "admin_gateway_restart", params=[parameter("id", "path", True)])
    add("get", "/admin/accounts", "List accounts", "admin_accounts_list")
    add("post", "/admin/accounts", "Create or update account", "admin_accounts_upsert", body=ref("AccountCreateRequest"))
    add("delete", "/admin/accounts/{id}", "Delete account", "admin_accounts_delete", params=[parameter("id", "path", True), parameter("force", "query")])
    add("put", "/admin/market-data", "Select shared market-data gateway", "admin_market_data_select", body=ref("SharedMdRequest"))
    add("get", "/admin/archive/status", "Proxy archive status", "admin_archive_status")
    add("post", "/admin/archive/backup", "Trigger archive backup via admin proxy", "admin_archive_backup", params=[parameter("keep", "query")])


def build_agent(paths: dict[str, Any]) -> None:
    agent_servers = [
        {"url": SERVER_AGENT_TLS, "description": "Remote agent HTTPS/mTLS endpoint"},
        {"url": SERVER_AGENT_UDS, "description": "Local agent Unix socket (use a UDS-aware HTTP client or curl --unix-socket)"},
    ]
    agent_security = [{"agentTokenHeader": []}, {"bearerAuth": []}]

    def add(method: str, path: str, summary: str, op_id: str, **extra: Any) -> None:
        op: dict[str, Any] = {
            "tags": ["agent"],
            "summary": summary,
            "operationId": op_id,
            "servers": agent_servers,
            "security": agent_security,
            "responses": {
                "200": response("OK", extra.pop("schema", ref("JsonObject"))),
                "400": error_response("Bad request"),
                "401": error_response("Unauthorized"),
                "404": error_response("Not found"),
            },
        }
        op.update(extra)
        paths.setdefault(path, {})[method] = op

    add("get", "/v1/info", "Agent info and uptime", "agent_info")
    add("get", "/v1/gateways", "List managed gateways", "agent_gateways_list", schema={
        "type": "object",
        "properties": {"gateways": {"type": "array", "items": {"type": "object", "additionalProperties": True}}},
        "additionalProperties": True,
    })
    add("get", "/v1/gateways/{id}", "Get managed gateway status", "agent_gateway_get", parameters=[parameter("id", "path", True)])
    add("put", "/v1/gateways/{id}", "Create or update managed gateway", "agent_gateway_put", parameters=[parameter("id", "path", True)], requestBody={"required": True, "content": json_content(ref("ManagedGatewaySpec"))})
    add("delete", "/v1/gateways/{id}", "Delete managed gateway", "agent_gateway_delete", parameters=[parameter("id", "path", True)])
    add("post", "/v1/gateways/{id}/restart", "Restart managed gateway", "agent_gateway_restart", parameters=[parameter("id", "path", True)])


def build_archive(paths: dict[str, Any]) -> None:
    archive_servers = [{"url": SERVER_ARCHIVE, "description": "Archive daemon HTTP(S) API"}]
    archive_security = [{"bearerAuth": []}, {"archiveRawToken": []}]

    def add(
        method: str,
        path: str,
        summary: str,
        op_id: str,
        *,
        description: str = "",
        params: list[dict[str, Any]] | None = None,
        body: dict[str, Any] | None = None,
        schema: dict[str, Any] | None = None,
        ok_content: dict[str, Any] | None = None,
    ) -> None:
        op: dict[str, Any] = {
            "tags": ["archive"],
            "summary": summary,
            "operationId": op_id,
            "servers": archive_servers,
            "security": archive_security,
            "parameters": params or [],
            "responses": {
                "200": (
                    {"description": "OK", "content": ok_content}
                    if ok_content is not None
                    else response("OK", schema or ref("JsonObject"))
                ),
                "400": error_response("Bad request"),
                "401": error_response("Unauthorized"),
                "404": error_response("Not found"),
                "501": error_response("Feature not configured/implemented"),
            },
        }
        if description:
            op["description"] = description
        if body is not None:
            op["requestBody"] = {"required": True, "content": json_content(body)}
        paths.setdefault(path, {})[method] = op

    add("get", "/v1/status", "Archive daemon status", "archive_status", description="Schema version, K-line/tick counts, temp/db status, tick collector state.")
    add("post", "/v1/backup", "Export DuckDB backup", "archive_backup", params=[parameter("keep", "query")], description="Runs DuckDB EXPORT DATABASE into backup_dir/backup_<ms> and prunes older backups beyond keep.")
    add(
        "get",
        "/v1/klines",
        "Query archived K-lines",
        "archive_klines",
        params=[
            parameter("symbol", "query", True),
            parameter("duration_ns", "query", True),
            parameter("limit", "query"),
            parameter("before_ns", "query"),
            parameter("start_ns", "query"),
            parameter("end_ns", "query"),
        ],
        schema=ref("KlineResponse"),
    )
    add(
        "get",
        "/v1/coverage",
        "Query archived series coverage",
        "archive_coverage",
        params=[parameter("symbol", "query", True), parameter("duration_ns", "query", True)],
    )
    add(
        "get",
        "/v1/ticks",
        "Query archived ticks",
        "archive_ticks",
        params=[parameter("symbol", "query", True), parameter("limit", "query")],
    )
    add("post", "/v1/ticks/ingest", "Ingest ticks into parquet store", "archive_ticks_ingest", body=ref("TickIngestRequest"))
    add("get", "/v1/jobs", "List archive jobs", "archive_jobs_list", schema={
        "type": "object",
        "properties": {"jobs": {"type": "array", "items": {"type": "object", "additionalProperties": True}}},
        "additionalProperties": True,
    })
    add("post", "/v1/jobs", "Submit archive job", "archive_jobs_submit", body=ref("JobSubmitRequest"), description="kinds: backfill, update, derive, compact_ticks, import.")
    add("get", "/v1/jobs/{id}", "Get archive job", "archive_job_get", params=[parameter("id", "path", True)])
    add("post", "/v1/jobs/{id}/cancel", "Cancel archive job", "archive_job_cancel", params=[parameter("id", "path", True)])
    add("get", "/v1/services/tick", "Tick collector status", "archive_tick_status", schema={
        "type": "object",
        "properties": {
            "enabled": {"type": "boolean"},
            "running": {"type": "boolean"},
            "symbols": {"type": "integer"},
        },
        "additionalProperties": True,
    })
    add("post", "/v1/services/tick/start", "Start tick collector", "archive_tick_start")
    add("post", "/v1/services/tick/stop", "Stop tick collector", "archive_tick_stop")


def build_spec() -> dict[str, Any]:
    inventory = json.loads((ROOT / "contracts/inventory/rest_node.json").read_text(encoding="utf-8"))
    ws_inventory = json.loads((ROOT / "contracts/inventory/ws.json").read_text(encoding="utf-8"))
    ipc_inventory = json.loads((ROOT / "contracts/inventory/ipc.json").read_text(encoding="utf-8"))
    manifest = json.loads((ROOT / "contracts/inventory/manifest.json").read_text(encoding="utf-8"))
    version = str(manifest.get("baseline", {}).get("product_version", "0.5.1"))

    schemas = build_schemas()
    paths: dict[str, Any] = {}

    build_node_public(paths, inventory, schemas)
    build_admin(paths)
    build_agent(paths)
    build_archive(paths)

    # /healthz is shared across services; keep one operation with per-service servers.
    health_paths = paths.get("/healthz", {})
    if "get" in health_paths:
        health_paths["get"]["summary"] = "Service health check"
        health_paths["get"]["description"] = (
            "Health check endpoint implemented by the node public API, node admin API, "
            "archive daemon and gateway agent. All variants return JSON with `ok: true`."
        )
        health_paths["get"]["servers"] = [
            {"url": SERVER_NODE, "description": "Node public API"},
            {"url": SERVER_ADMIN, "description": "Node admin API"},
            {"url": SERVER_ARCHIVE, "description": "Archive daemon"},
            {"url": SERVER_AGENT_TLS, "description": "Remote agent mTLS"},
            {"url": SERVER_AGENT_UDS, "description": "Local agent UDS"},
        ]
        health_paths["get"]["security"] = [{}, {"nodeBearer": []}, {"nodeTokenHeader": []}]
    metrics_paths = paths.get("/metrics", {})
    if "get" in metrics_paths:
        metrics_paths["get"]["servers"] = [
            {"url": SERVER_NODE, "description": "Node public JSON metrics"},
            {"url": SERVER_ADMIN, "description": "Node admin Prometheus metrics"},
            {"url": SERVER_ARCHIVE, "description": "Archive Prometheus metrics"},
            {"url": SERVER_AGENT_TLS, "description": "Remote agent Prometheus metrics"},
            {"url": SERVER_AGENT_UDS, "description": "Local agent Prometheus metrics"},
        ]
        metrics_paths["get"]["security"] = [{}, {"nodeBearer": []}, {"nodeTokenHeader": []}, {"adminTokenHeader": []}, {"agentTokenHeader": []}, {"bearerAuth": []}]
    # Documentation endpoints are unauthenticated in the node public router by default.
    for doc_path in ("/openapi.json", "/openapi.yaml", "/docs"):
        if doc_path in paths and "get" in paths[doc_path]:
            paths[doc_path]["get"]["security"] = []
            paths[doc_path]["get"].setdefault(
                "servers", [{"url": SERVER_NODE, "description": "Node public API"}]
            )

    spec: dict[str, Any] = {
        "openapi": "3.1.0",
        "info": {
            "title": "TQSDK Backend API",
            "version": version,
            "description": (
                "Unified OpenAPI 3.1 contract for the TQSDK manager-mode stack.\n\n"
                "Services covered:\n"
                "- Node public HTTP API (`127.0.0.1:18081`) and WebSocket `/stream`\n"
                "- Web console API proxy (`127.0.0.1:18085/api`)\n"
                "- Node admin API (`127.0.0.1:18084`) with `x-tqsdk-admin-token` or Bearer auth\n"
                "- Gateway agent HTTP/mTLS API (`127.0.0.1:18443` or local UDS `run/agent.sock`)\n"
                "- Archive daemon HTTP(S) API (`127.0.0.1:18093`)\n\n"
                "Operation-level `servers` select the correct port for Try-it-out requests. "
                "Internal WebSocket frames and gateway IPC frames are documented in the "
                "`x-tqsdk-websocket` and `x-tqsdk-ipc` extensions.\n\n"
                "Account-scoped endpoints accept `account=<id>`; when a single account is "
                "configured the server maps requests to that account. Business order "
                "rejections are returned as HTTP 200 with `success=false` and `error`.\n\n"
                "Security is deployment-dependent: node public Bearer auth and archive token "
                "auth are optional and enabled by config; admin and agent APIs require tokens "
                "when configured."
            ),
            "license": {"name": "Proprietary", "identifier": "LicenseRef-Proprietary"},
        },
        "servers": [
            {"url": SERVER_NODE, "description": "Node public API"},
            {"url": SERVER_PROXY, "description": "Web console proxy to node public API (/api)"},
        ],
        "tags": [{"name": key, "description": value} for key, value in NODE_TAGS.items()],
        "security": [{}, {"nodeBearer": []}, {"nodeTokenHeader": []}],
        "paths": dict(sorted(paths.items())),
        "components": {
            "schemas": schemas,
            "securitySchemes": {
                "nodeBearer": {"type": "http", "scheme": "bearer", "description": "Optional node public Bearer token (serve.auth_token)."},
                "nodeTokenHeader": {
                    "type": "apiKey",
                    "in": "header",
                    "name": "x-tqsdk-token",
                    "description": "Optional node public raw token header (alternative to Bearer).",
                },
                "adminTokenHeader": {
                    "type": "apiKey",
                    "in": "header",
                    "name": "x-tqsdk-admin-token",
                    "description": "Node admin token; token_file is re-read on each request for hot rotation.",
                },
                "bearerAuth": {"type": "http", "scheme": "bearer", "description": "Bearer token (node public, admin, agent, archive)."},
                "agentTokenHeader": {
                    "type": "apiKey",
                    "in": "header",
                    "name": "x-tqsdk-agent-token",
                    "description": "Gateway agent token; token_file is re-read on each request.",
                },
                "archiveRawToken": {
                    "type": "apiKey",
                    "in": "header",
                    "name": "Authorization",
                    "description": "Archive also accepts the raw token directly in Authorization (or as 'Bearer <token>').",
                },
            },
        },
        "x-tqsdk-websocket": {
            "endpoint": ws_inventory.get("endpoint"),
            "client_messages": ws_inventory.get("client_messages"),
            "server_messages": ws_inventory.get("server_messages"),
            "payload_shapes": ws_inventory.get("payload_shapes"),
            "semantics": ws_inventory.get("semantics"),
            "parse_errors": ws_inventory.get("parse_errors"),
        },
        "x-tqsdk-ipc": {
            "transport": ipc_inventory.get("transport"),
            "frame_types": ipc_inventory.get("frame_types"),
            "bodies": ipc_inventory.get("bodies"),
            "services": ipc_inventory.get("services"),
            "streams": ipc_inventory.get("streams"),
            "payload_shapes": ipc_inventory.get("payload_shapes"),
            "note": "Internal gateway/agent IPC contract (MessagePack or JSON frames). Node/agent public HTTP endpoints wrap these operations; language clients should normally use the HTTP/WS APIs.",
        },
        "x-tqsdk-observability": {
            "prometheus_endpoints": [
                {"url": "http://127.0.0.1:18084/admin/metrics", "auth": "x-tqsdk-admin-token or Bearer", "metrics": "tqsdk_node_*"},
                {"url": "http://127.0.0.1:18093/metrics", "auth": "optional archive token", "metrics": "tqsdk_archive_*"},
                {"url": "http://127.0.0.1:18443/metrics", "auth": "agent token", "metrics": "tqsdk_agent_*"},
                {"url": "http://127.0.0.1:9095/metrics", "auth": "none (loopback ops exporter)", "metrics": "tqsdk_ops_* (disk/backup/cert)"},
            ],
            "grafana": "http://127.0.0.1:3000",
            "alertmanager": "http://127.0.0.1:9093",
            "prometheus": "http://127.0.0.1:9090",
        },
        "x-tqsdk-docs": {
            "openapi_json": "http://127.0.0.1:18081/openapi.json",
            "openapi_yaml": "http://127.0.0.1:18081/openapi.yaml",
            "swagger_ui": "http://127.0.0.1:18081/docs",
            "web_proxy_json": "http://127.0.0.1:18085/api/openapi.json",
        },
    }
    merge_metrics_content(spec)
    return spec


def validate(spec: dict[str, Any], inventory: dict[str, Any]) -> None:
    methods = {"get", "post", "put", "delete", "patch", "options", "head"}
    errors: list[str] = []
    for route in inventory["routes"]:
        path = route["path"]
        method = route["method"].lower()
        if method not in methods:
            continue
        if method not in spec["paths"].get(path, {}):
            errors.append(f"missing inventory route {route['method']} {path}")
    # Verify all local schema references resolve.
    schema_names = set(spec["components"]["schemas"])

    def walk(node: Any) -> None:
        if isinstance(node, dict):
            target = node.get("$ref")
            if isinstance(target, str) and target.startswith("#/components/schemas/"):
                name = target.rsplit("/", 1)[-1]
                if name not in schema_names:
                    errors.append(f"unresolved schema ref {target}")
            for value in node.values():
                walk(value)
        elif isinstance(node, list):
            for value in node:
                walk(value)

    walk(spec)
    if errors:
        raise SystemExit("\n".join(errors))


def main() -> int:
    import yaml

    spec = build_spec()
    inventory = json.loads((ROOT / "contracts/inventory/rest_node.json").read_text(encoding="utf-8"))
    validate(spec, inventory)
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    json_path = OUT_DIR / "tqsdk.openapi.json"
    yaml_path = OUT_DIR / "tqsdk.openapi.yaml"
    json_path.write_text(
        json.dumps(spec, ensure_ascii=False, indent=2, sort_keys=False) + "\n",
        encoding="utf-8",
    )
    yaml_path.write_text(
        yaml.safe_dump(spec, allow_unicode=True, sort_keys=False, width=120),
        encoding="utf-8",
    )
    path_count = len(spec["paths"])
    op_count = sum(len(v) for v in spec["paths"].values())
    print(
        json.dumps(
            {
                "ok": True,
                "json": str(json_path),
                "yaml": str(yaml_path),
                "paths": path_count,
                "operations": op_count,
                "schemas": len(spec["components"]["schemas"]),
            },
            ensure_ascii=False,
        )
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
