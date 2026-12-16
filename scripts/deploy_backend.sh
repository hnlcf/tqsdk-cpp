#!/usr/bin/env bash
# Install a built backend into the deployment directory with backup,
# config permission hardening, service restart, health verification and
# automatic rollback on failure.
#
# Usage:
#   ./scripts/deploy_backend.sh                    # deploy dist/backend to $TQSDK_HOME
#   ./scripts/deploy_backend.sh --source dist/backend --install-dir /srv/tqsdk
#   ./scripts/deploy_backend.sh --dry-run
#   ./scripts/deploy_backend.sh --no-health --no-restart
#   ./scripts/deploy_backend.sh --install-units
# Manager-mode deployment only (agent + shared MD + dynamic TD gateways).
set -Eeuo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SOURCE="${TQSDK_BACKEND_OUT_DIR:-$ROOT/dist/backend}"
INSTALL_DIR="${TQSDK_HOME:-/home/hnlcf/Applications/tqsdk}"
NODE_URL="${TQSDK_NODE_URL:-http://127.0.0.1:18081}"
ARCHIVE_URL="${TQSDK_ARCHIVE_URL:-http://127.0.0.1:18093}"
WEB_URL="${TQSDK_WEB_URL:-http://127.0.0.1:18085}"
WEB_DIST="${TQSDK_WEB_DIST:-$ROOT/board/apps/web/dist}"
HEALTH_TIMEOUT="${TQSDK_HEALTH_TIMEOUT:-30}"
CHECK_HEALTH=1
CHECK_ARCHIVE=1
RESTART=1
ROLLBACK=1
INSTALL_UNITS=0
REQUIRE_READY=0
DRY_RUN=0
UNITS="${TQSDK_UNITS:-tqsdk-agent.service tqsdk-node.service tqsdk-archived.service tqsdk-web.service}"

fatal() {
    echo "deploy failed: $*" >&2
    exit 1
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --source) SOURCE="${2:?--source requires a directory}"; shift 2 ;;
        --install-dir) INSTALL_DIR="${2:?--install-dir requires a directory}"; shift 2 ;;
        --node-url) NODE_URL="${2:?--node-url requires a URL}"; shift 2 ;;
        --archive-url) ARCHIVE_URL="${2:?--archive-url requires a URL}"; shift 2 ;;
        --health-timeout) HEALTH_TIMEOUT="${2:?--health-timeout requires seconds}"; shift 2 ;;
        --no-health) CHECK_HEALTH=0; shift ;;
        --no-archive-check) CHECK_ARCHIVE=0; shift ;;
        --no-restart) RESTART=0; shift ;;
        --no-rollback) ROLLBACK=0; shift ;;
        --install-units) INSTALL_UNITS=1; shift ;;
        --require-ready) REQUIRE_READY=1; shift ;;
        --dry-run) DRY_RUN=1; shift ;;
        -h|--help)
            sed -n '2,12p' "$0" | sed 's/^# \{0,1\}//'
            exit 0
            ;;
        *) echo "unknown argument: $1" >&2; exit 2 ;;
    esac
done

SOURCE="$(cd "$SOURCE" && pwd)" || fatal "source directory not found"

for binary in tqsdk-gw tqsdk-agent tqsdk-node tqsdk-archived tqsdk-archive-cli; do
    [[ -x "$SOURCE/bin/$binary" ]] || fatal "missing executable $SOURCE/bin/$binary"
done
[[ -d "$SOURCE/lib" ]] || fatal "missing $SOURCE/lib"

mkdir -p "$INSTALL_DIR"
INSTALL_DIR="$(cd "$INSTALL_DIR" && pwd)"

if [[ "$DRY_RUN" == "1" ]]; then
    echo "would deploy $SOURCE -> $INSTALL_DIR (manager mode)"
    echo "units: $UNITS"
    echo "binaries: tqsdk-gw tqsdk-agent tqsdk-node tqsdk-archived tqsdk-archive-cli"
    echo "health: node=$NODE_URL archive=$ARCHIVE_URL timeout=${HEALTH_TIMEOUT}s"
    exit 0
fi

mkdir -p "$INSTALL_DIR"/{bin,lib,config,run,archive,logs}
chmod 0755 "$INSTALL_DIR/bin" "$INSTALL_DIR/lib" "$INSTALL_DIR/archive" "$INSTALL_DIR/logs"
chmod 0700 "$INSTALL_DIR/config" "$INSTALL_DIR/run"
HAS_WEB=0
if [[ -f "$WEB_DIST/index.html" ]]; then
    HAS_WEB=1
fi

# Seed missing configs from shipped examples without ever touching existing
# deployment secrets. Examples contain no real credentials.
seed_config() {
    local example="$1" target="$2"
    if [[ ! -f "$INSTALL_DIR/config/$target" && -f "$ROOT/config/$example" ]]; then
        install -m 0600 "$ROOT/config/$example" "$INSTALL_DIR/config/$target"
        echo "seeded $INSTALL_DIR/config/$target"
    fi
}
seed_config node.manager.toml.example node.toml
seed_config agent.toml.example agent.toml
seed_config archive.toml.example archive.toml
# Fresh installs need the non-secret cache include group referenced by
# node.manager.toml.example. Never copy other shared groups recursively because
# local developer deployments may contain credentials there.
if [[ ! -e "$INSTALL_DIR/config/shared/cache.toml" && -f "$ROOT/config/shared/cache.toml" ]]; then
    mkdir -p "$INSTALL_DIR/config/shared"
    chmod 0700 "$INSTALL_DIR/config/shared"
    install -m 0600 "$ROOT/config/shared/cache.toml" "$INSTALL_DIR/config/shared/cache.toml"
fi

# Never leave secrets world-readable.
find "$INSTALL_DIR/config" -maxdepth 2 -type f \( -name '*.toml' -o -name '*.env' -o -name '*.json' \) \
    -exec chmod 0600 {} +
find "$INSTALL_DIR/run" -maxdepth 1 -type f -exec chmod 0600 {} + 2>/dev/null || true

# Validate configuration using the staged binaries before swapping anything.
if [[ -f "$INSTALL_DIR/config/node.toml" ]]; then
    (cd "$INSTALL_DIR" && LD_LIBRARY_PATH="$SOURCE/lib${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}" \
        "$SOURCE/bin/tqsdk-node" -c config/node.toml --check-config >/dev/null) \
        || fatal "node configuration check failed"
fi
if [[ -f "$INSTALL_DIR/config/agent.toml" ]]; then
    (cd "$INSTALL_DIR" && LD_LIBRARY_PATH="$SOURCE/lib${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}" \
        "$SOURCE/bin/tqsdk-agent" -c config/agent.toml --check-config >/dev/null) \
        || fatal "agent configuration check failed"
fi

if [[ "$INSTALL_UNITS" == "1" ]]; then
    mkdir -p "$HOME/.config/systemd/user"
    SINGBOX_BIN="${TQSDK_SINGBOX_BIN:-}"
    if [[ -z "$SINGBOX_BIN" ]]; then
        for candidate in "$INSTALL_DIR/bin/sing-box" \
            "$HOME/.local/share/v2rayN/bin/sing_box/sing-box" \
            "$(command -v sing-box 2>/dev/null || true)"; do
            if [[ -n "$candidate" && -x "$candidate" ]]; then
                SINGBOX_BIN="$candidate"
                break
            fi
        done
    fi
    for unit in tqsdk-agent.service tqsdk-node.service tqsdk-archived.service \
        tqsdk-alert-failed.service tqsdk-live-manager-smoke.service tqsdk-live-manager-smoke.timer \
        tqsdk-live-soak.service tqsdk-live-reconcile.service tqsdk-live-infra.service \
        tqsdk-live-acceptance-readonly.service tqsdk-live-acceptance-readonly.timer \
        tqsdk-archive-backup.service tqsdk-archive-backup.timer \
        tqsdk-archive-compact.service tqsdk-archive-compact.timer \
        tqsdk-archive-update.service tqsdk-archive-update.timer \
        tqsdk-singbox-pool.service \
        tqsdk-retention.service tqsdk-retention.timer \
        tqsdk-cert-rotate.service tqsdk-cert-rotate.timer tqsdk-web.service; do
        src="$ROOT/deploy/systemd/$unit"
        [[ -f "$src" ]] || continue
        if [[ "$unit" == "tqsdk-web.service" && "$HAS_WEB" != "1" && ! -d "$INSTALL_DIR/web" ]]; then
            continue
        fi
        if [[ "$unit" == "tqsdk-singbox-pool.service" && -z "$SINGBOX_BIN" ]]; then
            echo "skipping $unit: sing-box binary not found (set TQSDK_SINGBOX_BIN)" >&2
            continue
        fi
        sed -e "s|@INSTALL_DIR@|$INSTALL_DIR|g" -e "s|@SINGBOX_BIN@|$SINGBOX_BIN|g" \
            "$src" > "$HOME/.config/systemd/user/$unit"
        chmod 0644 "$HOME/.config/systemd/user/$unit"
    done
    systemctl --user daemon-reload
fi

STAMP="$(date -u +%Y%m%dT%H%M%SZ)"
DEPLOY_DIR="$INSTALL_DIR/.deploy/$STAMP"
BACKUP_DIR="$INSTALL_DIR/.backups/$STAMP"
mkdir -p "$DEPLOY_DIR" "$BACKUP_DIR"
if [[ -d "$INSTALL_DIR/bin" ]]; then cp -a "$INSTALL_DIR/bin" "$BACKUP_DIR/bin"; fi
if [[ -d "$INSTALL_DIR/lib" ]]; then cp -a "$INSTALL_DIR/lib" "$BACKUP_DIR/lib"; fi
if [[ -d "$INSTALL_DIR/web" ]]; then cp -a "$INSTALL_DIR/web" "$BACKUP_DIR/web"; fi

STAGE="$DEPLOY_DIR/new"
mkdir -p "$STAGE"
cp -a "$SOURCE/bin" "$STAGE/bin"
cp -a "$SOURCE/lib" "$STAGE/lib"
if [[ "$HAS_WEB" == "1" ]]; then
    cp -a "$WEB_DIST" "$STAGE/web"
    chmod -R u=rwX,go=rX "$STAGE/web"
fi
if [[ -f "$SOURCE/build-info.txt" ]]; then
    install -m 0644 "$SOURCE/build-info.txt" "$STAGE/bin/build-info.txt"
fi
# Keep operational/soak helpers available beside the deployed binaries;
# the systemd smoke unit invokes bin/full_chain_smoke.sh.
for helper in full_chain_smoke.sh live_healthcheck.sh simnow_acceptance.py \
    ctp_session_soak.py ctp_daily_reconcile.py ctp_daily_reconcile_loop.sh \
    manager_local_smoke.py tqsdk_admin.py provision_manager_local.py tqsdk_alert.py \
    run_live_acceptance.sh run_live_soak.sh run_live_reconcile.sh run_live_infra_monitor.sh \
    gen_mtls_certs.sh rotate_mtls_certs.sh tqsdk_cert_status.py tqsdk_retention.py \
    tqsdk_backup_sync.py run_archive_backup.sh run_archive_compact.sh run_archive_update.sh \
    gen_singbox_pool.py alert_webhook_bridge.py ops_exporter.py \
    reverse_ssh_tunnel.sh tqsdk_web.py; do
    if [[ -f "$ROOT/scripts/$helper" ]]; then
        install -m 0755 "$ROOT/scripts/$helper" "$STAGE/bin/$helper"
    fi
done
chmod 0755 "$STAGE/bin"/*
if [[ -d "$ROOT/deploy/prometheus" ]]; then
    mkdir -p "$INSTALL_DIR/prometheus"
    chmod 0755 "$INSTALL_DIR/prometheus"
    install -m 0644 "$ROOT/deploy/prometheus/tqsdk-scrape.example.yml" \
        "$INSTALL_DIR/prometheus/tqsdk-scrape.example.yml"
    install -m 0644 "$ROOT/deploy/prometheus/tqsdk-alerts.rules.yml" \
        "$INSTALL_DIR/prometheus/tqsdk-alerts.rules.yml"
fi

# Keep old directories until verification succeeds so rollback is instant.
if [[ -d "$INSTALL_DIR/bin" ]]; then mv "$INSTALL_DIR/bin" "$DEPLOY_DIR/pre-bin"; fi
if [[ -d "$INSTALL_DIR/lib" ]]; then mv "$INSTALL_DIR/lib" "$DEPLOY_DIR/pre-lib"; fi
mv "$STAGE/bin" "$INSTALL_DIR/bin"
mv "$STAGE/lib" "$INSTALL_DIR/lib"
if [[ "$HAS_WEB" == "1" ]]; then
    if [[ -d "$INSTALL_DIR/web" ]]; then mv "$INSTALL_DIR/web" "$DEPLOY_DIR/pre-web"; fi
    mv "$STAGE/web" "$INSTALL_DIR/web"
fi
chmod 0755 "$INSTALL_DIR/bin" "$INSTALL_DIR/lib"
find "$INSTALL_DIR/lib" -maxdepth 1 -type f -name '*.so*' -exec chmod 0755 {} +

active_units() {
    local unit
    for unit in $UNITS; do
        if systemctl --user list-unit-files --no-legend "$unit" 2>/dev/null | grep -q "^${unit}[[:space:]]"; then
            printf '%s\n' "$unit"
        fi
    done
}

restart_services() {
    [[ "$RESTART" == "1" ]] || return 0
    local units=()
    while IFS= read -r unit; do
        [[ -n "$unit" ]] && units+=("$unit")
    done < <(active_units)
    if (( ${#units[@]} == 0 )); then
        echo "no user systemd units matched; skipping restart"
        return 0
    fi
    echo "restarting: ${units[*]}"
    systemctl --user restart "${units[@]}"
}

health_check() {
    local deadline=$((SECONDS + HEALTH_TIMEOUT))
    while :; do
        local ok=1
        if ! curl -fsS --max-time 2 "$NODE_URL/healthz" | jq -e '.ok == true' >/dev/null 2>&1; then
            ok=0
        fi
        if [[ "$CHECK_ARCHIVE" == "1" ]]; then
            if ! curl -fsS --max-time 2 "$ARCHIVE_URL/healthz" | jq -e '.ok == true' >/dev/null 2>&1; then
                ok=0
            fi
        fi
        if [[ "$REQUIRE_READY" == "1" ]]; then
            if ! curl -fsS --max-time 2 "$NODE_URL/readyz" >/dev/null 2>&1; then
                ok=0
            fi
        fi
        if [[ "$RESTART" == "1" ]] && systemctl --user list-unit-files --no-legend tqsdk-agent.service 2>/dev/null | grep -q '^tqsdk-agent.service[[:space:]]'; then
            if ! systemctl --user is-active --quiet tqsdk-agent.service 2>/dev/null; then
                ok=0
            fi
        fi
        if [[ "$RESTART" == "1" ]] && systemctl --user list-unit-files --no-legend tqsdk-web.service 2>/dev/null | grep -q '^tqsdk-web.service[[:space:]]'; then
            if ! systemctl --user is-active --quiet tqsdk-web.service 2>/dev/null; then
                ok=0
            elif ! curl -fsS --max-time 2 "$WEB_URL/healthz" | jq -e '.ok == true' >/dev/null 2>&1; then
                ok=0
            fi
        fi
        if [[ "$ok" == "1" ]]; then
            echo "health check passed"
            return 0
        fi
        if (( SECONDS >= deadline )); then
            echo "health check timed out after ${HEALTH_TIMEOUT}s (node=$NODE_URL archive=$ARCHIVE_URL)" >&2
            return 1
        fi
        sleep 1
    done
}

restore_previous() {
    rm -rf "$INSTALL_DIR/bin" "$INSTALL_DIR/lib" "$INSTALL_DIR/web"
    if [[ -d "$DEPLOY_DIR/pre-bin" ]]; then mv "$DEPLOY_DIR/pre-bin" "$INSTALL_DIR/bin"; fi
    if [[ -d "$DEPLOY_DIR/pre-lib" ]]; then mv "$DEPLOY_DIR/pre-lib" "$INSTALL_DIR/lib"; fi
    if [[ -d "$DEPLOY_DIR/pre-web" ]]; then mv "$DEPLOY_DIR/pre-web" "$INSTALL_DIR/web"; fi
}

restart_services
if [[ "$CHECK_HEALTH" == "1" ]] && ! health_check; then
    if [[ "$ROLLBACK" == "1" && -d "$DEPLOY_DIR/pre-bin" ]]; then
        echo "rolling back to previous release" >&2
        restore_previous
        restart_services
        health_check || true
    fi
    exit 1
fi

rm -rf "$DEPLOY_DIR"
# Keep the five most recent manual rollback backups.
ls -1dt "$INSTALL_DIR/.backups"/* 2>/dev/null | tail -n +6 | xargs -r rm -rf
echo "deployed $STAMP to $INSTALL_DIR"
echo "backup: $BACKUP_DIR"
