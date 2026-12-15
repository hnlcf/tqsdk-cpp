#!/usr/bin/env bash
# Install and run the TQSDK Prometheus + Alertmanager + Grafana stack as user
# systemd services. Configuration templates live under deploy/monitoring/.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
INSTALL_DIR="${TQSDK_HOME:-/home/hnlcf/Applications/tqsdk}"
PROMETHEUS_VERSION="${PROMETHEUS_VERSION:-3.17.0}"
ALERTMANAGER_VERSION="${ALERTMANAGER_VERSION:-0.35.1}"
GRAFANA_VERSION="${GRAFANA_VERSION:-12.0.0}"
SKIP_DOWNLOAD=0
NO_START=0
VERIFY_ONLY=0
PROXY_URL="${TQSDK_DOWNLOAD_PROXY:-}"

usage() {
    cat <<'EOF'
Usage: scripts/deploy_monitoring.sh [options]

Options:
  --home DIR        TQSDK deployment home (default: $TQSDK_HOME or /home/hnlcf/Applications/tqsdk)
  --skip-download   Reuse already bundled/extracted monitoring binaries
  --no-start        Render config and install units but do not start services
  --verify-only     Only run live verification against running services
  --proxy URL       HTTP(S) proxy for downloads (also honors HTTPS_PROXY/HTTP_PROXY)
  -h, --help        Show this help

Environment:
  TQSDK_ALERT_WEBHOOK_URL        Optional Alertmanager webhook receiver URL
  TQSDK_ALERT_WEBHOOK_TOKEN      Optional Bearer token for the webhook receiver
  TQSDK_GRAFANA_ADMIN_PASSWORD   Optional Grafana admin password (generated if unset)
EOF
}

while (($#)); do
    case "$1" in
        --home) INSTALL_DIR="$2"; shift 2 ;;
        --skip-download) SKIP_DOWNLOAD=1; shift ;;
        --no-start) NO_START=1; shift ;;
        --verify-only) VERIFY_ONLY=1; shift ;;
        --proxy) PROXY_URL="$2"; shift 2 ;;
        -h|--help) usage; exit 0 ;;
        *) echo "unknown option: $1" >&2; usage >&2; exit 2 ;;
    esac
done

log() { printf '[monitoring] %s\n' "$*"; }
die() { printf '[monitoring] ERROR: %s\n' "$*" >&2; exit 1; }

local_curl() {
    curl --noproxy '*' -fsS "$@"
}

wait_http() {
    local name="$1" url="$2" timeout="${3:-45}"
    local deadline=$((SECONDS + timeout))
    while :; do
        if local_curl --max-time 2 "$url" >/dev/null 2>&1; then
            log "$name ready"
            return 0
        fi
        if (( SECONDS >= deadline )); then
            die "$name did not become ready at $url within ${timeout}s"
        fi
        sleep 1
    done
}

MON="$INSTALL_DIR/monitoring"
BIN_DIR="$MON/bin"
CONFIG_DIR="$MON/config"
DOWNLOAD_DIR="$MON/downloads"
GRAFANA_DIR="$MON/grafana"
GRAFANA_APP="$MON/grafana-app"
UNIT_DIR="${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user"

CURL_PROXY_ARGS=()
if [[ -n "$PROXY_URL" ]]; then
    CURL_PROXY_ARGS=(-x "$PROXY_URL")
fi

fetch() {
    local url="$1" dest="$2"
    if [[ -s "$dest" ]]; then
        log "cached $(basename "$dest")"
        return 0
    fi
    mkdir -p "$(dirname "$dest")"
    log "downloading $(basename "$dest")"
    curl -fL --retry 3 --connect-timeout 20 --max-time 1200 \
        "${CURL_PROXY_ARGS[@]}" -o "$dest.part" "$url"
    mv "$dest.part" "$dest"
}

install_prometheus() {
    local tarball="$DOWNLOAD_DIR/prometheus-${PROMETHEUS_VERSION}.linux-amd64.tar.gz"
    local url="https://github.com/prometheus/prometheus/releases/download/v${PROMETHEUS_VERSION}/prometheus-${PROMETHEUS_VERSION}.linux-amd64.tar.gz"
    if [[ "$SKIP_DOWNLOAD" == "1" && -x "$BIN_DIR/prometheus" && -x "$BIN_DIR/promtool" ]]; then
        return 0
    fi
    fetch "$url" "$tarball"
    local extract="$DOWNLOAD_DIR/extract-prometheus"
    rm -rf "$extract"
    mkdir -p "$extract"
    tar -xzf "$tarball" -C "$extract"
    local srcdir="$extract/prometheus-${PROMETHEUS_VERSION}.linux-amd64"
    [[ -x "$srcdir/prometheus" ]] || die "prometheus binary missing in $tarball"
    install -m 0755 "$srcdir/prometheus" "$BIN_DIR/prometheus"
    install -m 0755 "$srcdir/promtool" "$BIN_DIR/promtool"
}

install_alertmanager() {
    local tarball="$DOWNLOAD_DIR/alertmanager-${ALERTMANAGER_VERSION}.linux-amd64.tar.gz"
    local url="https://github.com/prometheus/alertmanager/releases/download/v${ALERTMANAGER_VERSION}/alertmanager-${ALERTMANAGER_VERSION}.linux-amd64.tar.gz"
    if [[ "$SKIP_DOWNLOAD" == "1" && -x "$BIN_DIR/alertmanager" && -x "$BIN_DIR/amtool" ]]; then
        return 0
    fi
    fetch "$url" "$tarball"
    local extract="$DOWNLOAD_DIR/extract-alertmanager"
    rm -rf "$extract"
    mkdir -p "$extract"
    tar -xzf "$tarball" -C "$extract"
    local srcdir="$extract/alertmanager-${ALERTMANAGER_VERSION}.linux-amd64"
    [[ -x "$srcdir/alertmanager" ]] || die "alertmanager binary missing in $tarball"
    install -m 0755 "$srcdir/alertmanager" "$BIN_DIR/alertmanager"
    install -m 0755 "$srcdir/amtool" "$BIN_DIR/amtool"
}

install_grafana() {
    local tarball="$DOWNLOAD_DIR/grafana-${GRAFANA_VERSION}.linux-amd64.tar.gz"
    local url="https://dl.grafana.com/oss/release/grafana-${GRAFANA_VERSION}.linux-amd64.tar.gz"
    if [[ "$SKIP_DOWNLOAD" == "1" && -x "$GRAFANA_APP/bin/grafana" ]]; then
        return 0
    fi
    fetch "$url" "$tarball"
    local extract="$DOWNLOAD_DIR/extract-grafana"
    rm -rf "$extract"
    mkdir -p "$extract"
    tar -xzf "$tarball" -C "$extract"
    local srcdir
    srcdir="$(find "$extract" -mindepth 1 -maxdepth 1 -type d -name "grafana-*" | head -n 1)"
    [[ -n "$srcdir" ]] || die "grafana directory missing in $tarball"
    if [[ -x "$srcdir/bin/grafana" ]]; then
        :
    elif [[ -x "$srcdir/bin/grafana-server" ]]; then
        ln -sf grafana-server "$srcdir/bin/grafana"
    else
        die "grafana server binary missing in $tarball"
    fi
    rm -rf "$GRAFANA_APP.new"
    cp -a "$srcdir" "$GRAFANA_APP.new"
    rm -rf "$GRAFANA_APP"
    mv "$GRAFANA_APP.new" "$GRAFANA_APP"
}

render_template() {
    local src="$1" dest="$2"
    sed "s|@INSTALL_DIR@|$INSTALL_DIR|g" "$src" > "$dest"
}

prepare_dirs() {
    mkdir -p "$BIN_DIR" "$CONFIG_DIR" "$DOWNLOAD_DIR" \
        "$MON/prometheus/data" "$MON/alertmanager/data" \
        "$GRAFANA_DIR/data" "$GRAFANA_DIR/logs" "$GRAFANA_DIR/plugins" \
        "$GRAFANA_DIR/provisioning/datasources" "$GRAFANA_DIR/provisioning/dashboards" \
        "$GRAFANA_DIR/dashboards"
    chmod 0700 "$CONFIG_DIR" "$MON/prometheus" "$MON/alertmanager" "$GRAFANA_DIR"
}

render_config() {
    log "rendering monitoring configuration under $MON"
    install -m 0644 "$ROOT/deploy/prometheus/tqsdk-alerts.rules.yml" "$CONFIG_DIR/tqsdk-alerts.rules.yml"
    render_template "$ROOT/deploy/monitoring/prometheus.yml" "$CONFIG_DIR/prometheus.yml"
    python3 - "$ROOT/deploy/monitoring/alertmanager.yml" "$CONFIG_DIR/alertmanager.yml" \
        "$INSTALL_DIR" "${TQSDK_ALERT_WEBHOOK_URL:-}" "${TQSDK_ALERT_WEBHOOK_TOKEN:-}" <<'PY'
import json
import pathlib
import sys

src = pathlib.Path(sys.argv[1])
dst = pathlib.Path(sys.argv[2])
install_dir = sys.argv[3]
url = sys.argv[4].strip()
token = sys.argv[5].strip()
text = src.read_text(encoding="utf-8").replace("@INSTALL_DIR@", install_dir)
local_webhook = "http://127.0.0.1:9094/alerts"
lines = [
    "    webhook_configs:",
    f"      - url: {json.dumps(local_webhook)}",
    "        send_resolved: true",
]
if url and url.rstrip("/") != local_webhook:
    lines.extend([
        f"      - url: {json.dumps(url)}",
        "        send_resolved: true",
    ])
    if token:
        lines.extend([
            "        authorization:",
            "          type: Bearer",
            f"          credentials: {json.dumps(token)}",
        ])
block = "\n".join(lines)
text = text.replace("@ALERTMANAGER_DEFAULT_RECEIVER@", block)
dst.write_text(text, encoding="utf-8")
PY
    chmod 0600 "$CONFIG_DIR/prometheus.yml" "$CONFIG_DIR/alertmanager.yml"

    render_template "$ROOT/deploy/monitoring/grafana/provisioning/datasources/tqsdk.yml" \
        "$GRAFANA_DIR/provisioning/datasources/tqsdk.yml"
    render_template "$ROOT/deploy/monitoring/grafana/provisioning/dashboards/tqsdk.yml" \
        "$GRAFANA_DIR/provisioning/dashboards/tqsdk.yml"
    install -m 0644 "$ROOT/deploy/monitoring/grafana/dashboards/tqsdk-overview.json" \
        "$GRAFANA_DIR/dashboards/tqsdk-overview.json"
    render_template "$ROOT/deploy/monitoring/grafana/grafana.ini" "$GRAFANA_DIR/grafana.ini"
    chmod 0600 "$GRAFANA_DIR/grafana.ini"

    local password="${TQSDK_GRAFANA_ADMIN_PASSWORD:-}"
    if [[ -z "$password" ]]; then
        if [[ -s "$GRAFANA_DIR/admin.password" ]]; then
            password="$(cat "$GRAFANA_DIR/admin.password")"
        else
            password="$(python3 -c 'import secrets; print(secrets.token_hex(16))')"
        fi
    fi
    printf '%s\n' "$password" > "$GRAFANA_DIR/admin.password"
    chmod 0600 "$GRAFANA_DIR/admin.password"
    cat > "$GRAFANA_DIR/grafana.env" <<EOF
GF_SECURITY_ADMIN_USER=admin
GF_SECURITY_ADMIN_PASSWORD=$password
GF_SERVER_HTTP_ADDR=127.0.0.1
GF_SERVER_HTTP_PORT=3000
GF_USERS_ALLOW_SIGN_UP=false
GF_ANALYTICS_REPORTING_ENABLED=false
GF_ANALYTICS_CHECK_FOR_UPDATES=false
GF_ANALYTICS_CHECK_FOR_PLUGIN_UPDATES=false
EOF
    chmod 0600 "$GRAFANA_DIR/grafana.env"

    "$BIN_DIR/promtool" check config "$CONFIG_DIR/prometheus.yml"
    "$BIN_DIR/promtool" check rules "$CONFIG_DIR/tqsdk-alerts.rules.yml"
    "$BIN_DIR/amtool" check-config "$CONFIG_DIR/alertmanager.yml"
    log "monitoring configs validated"
}

install_units() {
    mkdir -p "$UNIT_DIR" "$INSTALL_DIR/bin"
    install -m 0755 "$ROOT/scripts/alert_webhook_bridge.py" \
        "$INSTALL_DIR/bin/alert_webhook_bridge.py"
    install -m 0755 "$ROOT/scripts/ops_exporter.py" \
        "$INSTALL_DIR/bin/ops_exporter.py"
    local unit
    for unit in tqsdk-alert-webhook.service tqsdk-ops-exporter.service \
        tqsdk-prometheus.service tqsdk-alertmanager.service tqsdk-grafana.service; do
        render_template "$ROOT/deploy/systemd/$unit" "$UNIT_DIR/$unit"
        chmod 0644 "$UNIT_DIR/$unit"
    done
    systemctl --user daemon-reload
    log "installed monitoring systemd user units"
}

start_services() {
    systemctl --user enable tqsdk-alert-webhook.service tqsdk-ops-exporter.service \
        tqsdk-prometheus.service tqsdk-alertmanager.service tqsdk-grafana.service
    systemctl --user restart tqsdk-alert-webhook.service tqsdk-ops-exporter.service \
        tqsdk-prometheus.service tqsdk-alertmanager.service tqsdk-grafana.service
    log "started monitoring services"
}

verify() {
    local prom="http://127.0.0.1:9090"
    local am="http://127.0.0.1:9093"
    local grafana="http://127.0.0.1:3000"
    local alert_webhook="http://127.0.0.1:9094"
    local ops_exporter="http://127.0.0.1:9095"
    local password
    password="$(cat "$GRAFANA_DIR/admin.password")"

    wait_http "alert-webhook" "$alert_webhook/healthz" 45
    wait_http "ops-exporter" "$ops_exporter/healthz" 45
    wait_http "prometheus" "$prom/-/ready" 45
    wait_http "alertmanager" "$am/-/ready" 45
    wait_http "grafana" "$grafana/api/health" 90

    local deadline=$((SECONDS + 75))
    local targets_json am_json missing jobs
    while :; do
        targets_json="$(local_curl "$prom/api/v1/targets" || true)"
        am_json="$(local_curl "$prom/api/v1/alertmanagers" || true)"
        missing="$(printf '%s' "$targets_json" | jq -r '[.data.activeTargets[] | select(.health != "up") | .labels.job] | unique | join(",")' 2>/dev/null || echo "pending")"
        jobs="$(printf '%s' "$targets_json" | jq -r '[.data.activeTargets[].labels.job] | unique | length' 2>/dev/null || echo 0)"
        local am_active
        am_active="$(printf '%s' "$am_json" | jq -r '.data.activeAlertmanagers | length' 2>/dev/null || echo 0)"
        if [[ -z "$missing" && "${jobs:-0}" -ge 4 && "${am_active:-0}" -ge 1 ]]; then
            break
        fi
        if (( SECONDS >= deadline )); then
            die "prometheus targets/alertmanager not ready (missing=${missing:-none} jobs=$jobs alertmanagers=$am_active)"
        fi
        sleep 2
    done
    log "prometheus scrape targets healthy ($jobs jobs) and Alertmanager connected"

    deadline=$((SECONDS + 75))
    local prom_alert=false am_alert=false
    while :; do
        if local_curl "$prom/api/v1/alerts" | jq -e '.data.alerts[] | select(.labels.alertname == "TqSdkWatchdog")' >/dev/null 2>&1; then
            prom_alert=true
        fi
        if local_curl "$am/api/v2/alerts?filter=alertname%3DTqSdkWatchdog" | jq -e 'length > 0' >/dev/null 2>&1; then
            am_alert=true
        fi
        if [[ "$prom_alert" == "true" && "$am_alert" == "true" ]]; then
            break
        fi
        if (( SECONDS >= deadline )); then
            die "watchdog alert did not reach Alertmanager (prometheus=$prom_alert alertmanager=$am_alert)"
        fi
        sleep 2
    done
    log "Prometheus -> Alertmanager watchdog alert delivery verified"

    # Real Alertmanager -> webhook receiver delivery drill (firing + resolved).
    local alert_log="$INSTALL_DIR/logs/alertmanager_alerts.jsonl"
    local probe_id firing_payload resolved_payload now_iso end_iso
    probe_id="deploy-$(date +%s)"
    now_iso="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
    end_iso="$(date -u -d '+1 second' +%Y-%m-%dT%H:%M:%SZ)"
    firing_payload="$(jq -n --arg id "$probe_id" --arg now "$now_iso" \
        '[{labels:{alertname:"TqSdkDeliveryProbe",severity:"warning",source:"deploy-verify",probe_id:$id},annotations:{summary:"TQSDK webhook delivery drill"},startsAt:$now}]')"
    resolved_payload="$(jq -n --arg id "$probe_id" --arg now "$now_iso" --arg end "$end_iso" \
        '[{labels:{alertname:"TqSdkDeliveryProbe",severity:"warning",source:"deploy-verify",probe_id:$id},annotations:{summary:"TQSDK webhook delivery drill"},startsAt:$now,endsAt:$end}]')"
    local_curl --max-time 5 -H 'Content-Type: application/json' -X POST \
        -d "$firing_payload" "$am/api/v2/alerts" >/dev/null
    deadline=$((SECONDS + 30))
    local firing_ok=false resolved_ok=false
    while (( SECONDS < deadline )); do
        if [[ -f "$alert_log" ]] && jq -e --arg id "$probe_id" \
            'select(.alertname == "TqSdkDeliveryProbe" and .labels.probe_id == $id and .status == "firing")' \
            "$alert_log" >/dev/null 2>&1; then
            firing_ok=true
            break
        fi
        sleep 1
    done
    [[ "$firing_ok" == "true" ]] \
        || die "Alertmanager firing webhook was not recorded in $alert_log"
    local_curl --max-time 5 -H 'Content-Type: application/json' -X POST \
        -d "$resolved_payload" "$am/api/v2/alerts" >/dev/null
    deadline=$((SECONDS + 30))
    while (( SECONDS < deadline )); do
        if jq -e --arg id "$probe_id" \
            'select(.alertname == "TqSdkDeliveryProbe" and .labels.probe_id == $id and .status == "resolved")' \
            "$alert_log" >/dev/null 2>&1; then
            resolved_ok=true
            break
        fi
        sleep 1
    done
    [[ "$resolved_ok" == "true" ]] \
        || die "Alertmanager resolved webhook was not recorded in $alert_log"
    log "Alertmanager webhook firing + resolved delivery verified ($probe_id)"

    local ds_json ds_health dashboard_json
    ds_json="$(local_curl -u "admin:$password" "$grafana/api/datasources/uid/tqsdk-prometheus")"
    printf '%s' "$ds_json" | jq -e '.uid == "tqsdk-prometheus" and .type == "prometheus"' >/dev/null \
        || die "Grafana Prometheus datasource missing: $ds_json"
    ds_health="$(local_curl -u "admin:$password" "$grafana/api/datasources/uid/tqsdk-prometheus/health" || true)"
    printf '%s' "$ds_health" | jq -e '.status == "OK"' >/dev/null \
        || die "Grafana datasource health failed: $ds_health"
    dashboard_json="$(local_curl -u "admin:$password" "$grafana/api/search?query=TQSDK")"
    printf '%s' "$dashboard_json" | jq -e 'any(.[]; .uid == "tqsdk-overview")' >/dev/null \
        || die "Grafana dashboard tqsdk-overview not provisioned: $dashboard_json"

    local node_val archive_val grafana_query ops_disk_free backup_count
    node_val="$(local_curl "$prom/api/v1/query?query=tqsdk_node_up" | jq -r '.data.result[0].value[1] // empty')"
    archive_val="$(local_curl "$prom/api/v1/query?query=tqsdk_archive_up" | jq -r '.data.result[0].value[1] // empty')"
    ops_disk_free="$(local_curl "$prom/api/v1/query?query=tqsdk_ops_disk_free_bytes" | jq -r '.data.result[0].value[1] // empty')"
    backup_count="$(local_curl "$prom/api/v1/query?query=tqsdk_ops_backup_count" | jq -r '.data.result[0].value[1] // empty')"
    [[ "$node_val" == "1" ]] || die "tqsdk_node_up is not 1 ($node_val)"
    [[ "$archive_val" == "1" ]] || die "tqsdk_archive_up is not 1 ($archive_val)"
    [[ -n "$ops_disk_free" ]] || die "tqsdk_ops_disk_free_bytes metric missing"
    [[ -n "$backup_count" && "$backup_count" -ge 1 ]] \
        || die "tqsdk_ops_backup_count missing or zero ($backup_count)"
    grafana_query="$(local_curl -u "admin:$password" "$grafana/api/datasources/proxy/uid/tqsdk-prometheus/api/v1/query?query=tqsdk_node_up")"
    printf '%s' "$grafana_query" | jq -e '.status == "success" and (.data.result | length) > 0' >/dev/null \
        || die "Grafana datasource proxy query failed: $grafana_query"

    local payload
    payload="$(jq -n \
        --arg prometheus "$prom" \
        --arg alertmanager "$am" \
        --arg grafana "$grafana" \
        --arg password_file "$GRAFANA_DIR/admin.password" \
        --argjson targets "$(printf '%s' "$targets_json" | jq '[.data.activeTargets[] | {job: .labels.job, instance: .labels.instance, health: .health, lastError: .lastError}]')" \
        --argjson watchdog "$(local_curl "$prom/api/v1/alerts" | jq '[.data.alerts[] | select(.labels.alertname == "TqSdkWatchdog") | {alert: .labels.alertname, state: .state}]')" \
        --argjson datasource "$(printf '%s' "$ds_health" | jq '{status, message}')" \
        --argjson webhook_drill "$(jq -n --arg id "$probe_id" --arg log "$alert_log" \
            '{firing: true, resolved: true, probe_id: $id, log_file: $log}')" \
        --arg alert_webhook "$alert_webhook" \
        --arg ops_exporter "$ops_exporter" \
        --arg ops_disk_free "$ops_disk_free" --arg backup_count "$backup_count" \
        --arg node_up "$node_val" --arg archive_up "$archive_val" \
        '{ok: true, prometheus: $prometheus, alertmanager: $alertmanager, alert_webhook: $alert_webhook, ops_exporter: $ops_exporter, grafana: $grafana, grafana_password_file: $password_file, node_up: $node_up, archive_up: $archive_up, ops_disk_free_bytes: $ops_disk_free, backup_count: $backup_count, targets: $targets, watchdog: $watchdog, webhook_drill: $webhook_drill, datasource_health: $datasource}')"
    printf '%s\n' "$payload" > "$MON/last-verify.json"
    chmod 0644 "$MON/last-verify.json"

    log "verification passed"
    printf '%s\n' "$payload" | jq '{ok, prometheus, alertmanager, alert_webhook, ops_exporter, grafana, grafana_password_file, node_up, archive_up, ops_disk_free_bytes, backup_count, watchdog, webhook_drill, datasource_health, targets: [.targets[] | {job, health}]}'
}

if [[ "$VERIFY_ONLY" == "0" ]]; then
    [[ -d "$INSTALL_DIR" ]] || die "deployment home not found: $INSTALL_DIR"
    prepare_dirs
    install_prometheus
    install_alertmanager
    install_grafana
    render_config
    install_units
    if [[ "$NO_START" == "0" ]]; then
        start_services
    fi
fi

if [[ "$NO_START" == "0" ]]; then
    verify
fi
