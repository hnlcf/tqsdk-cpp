#!/usr/bin/env bash
# CI-friendly manager fixture smoke.
#
# Exercises the local multi-gateway manager boundary without real CTP/TQ
# network access: admin security/CORS, shared-MD + per-account-TD split
# topology, managed remote agent flow, TLS identity/controller leases, agent
# lifecycle/hardening, option API, and CLI script loading. The Rust tests spin
# local fixture gateways/agents; this script bundles them for CI visibility.
set -Eeuo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

if [[ -z "${TQSDK_CTP_BRIDGE_LIB_DIR:-}" && -d "$ROOT/build-backend" ]]; then
    export TQSDK_CTP_BRIDGE_LIB_DIR="$ROOT/build-backend"
fi

echo "==> manager/admin/agent/serve fixture tests"
cargo test --offline -p tqsdk-node \
    --test admin_security \
    --test agent_configgen \
    --test managed_remote_agent \
    --test remote_gateway_tls \
    --test split_topology
cargo test --offline -p tqsdk-agent --test agent
cargo test --offline -p tqsdk-serve \
    --test options_api \
    --test readonly_surface \
    --test trading_ops \
    --test risk \
    --test multi_account
cargo test --offline -p tqsdk-archive --test ops --test node_tick_feed

echo "==> CLI script argument parsing"
python3 scripts/manager_local_smoke.py --help >/dev/null
python3 scripts/tqsdk_admin.py --help >/dev/null
python3 scripts/provision_manager_local.py --help >/dev/null
python3 scripts/ctp_session_soak.py --help >/dev/null
python3 scripts/ctp_daily_reconcile.py --help >/dev/null
bash -n scripts/deploy_backend.sh scripts/full_chain_smoke.sh \
    scripts/run_live_infra_monitor.sh scripts/run_live_soak.sh \
    scripts/run_live_reconcile.sh scripts/run_live_acceptance.sh

echo "manager fixture smoke: PASS"
