#!/usr/bin/env bash
#
# Phase 3 parity: the same C++ node talks either to the C++ fixture gateway or
# to the Rust gateway. Both gateways run mock MD + sim TD, so read/write models
# must match.
#
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

CPP_GW_PORT="${TQSDK_PHASE3_CPP_GW_PORT:-14361}"
RUST_GW_PORT="${TQSDK_PHASE3_RUST_GW_PORT:-14362}"
CPP_PORT="${TQSDK_PHASE3_CPP_PORT:-18096}"
RUST_PORT="${TQSDK_PHASE3_RUST_PORT:-18097}"
DIR="$(mktemp -d "$ROOT/run/phase3-parity.XXXXXX")"
PIDS=()

cleanup() {
    local status=$?
    for pid in "${PIDS[@]}"; do
        kill "$pid" 2>/dev/null || true
    done
    if [ "$status" -ne 0 ]; then
        echo "phase3 parity logs: $DIR" >&2
        for log in cpp-gw.log rust-gw.log cpp-node.log rust-node.log; do
            [ -f "$DIR/$log" ] || continue
            echo "--- $log ---" >&2
            tail -50 "$DIR/$log" >&2 || true
        done
    fi
    return "$status"
}
trap cleanup EXIT

if [ "${TQSDK_SKIP_BUILD:-0}" != "1" ]; then
    cmake --build build --target tqsdk-phase1-fixture-gw tqsdk-node -j2
    cargo build --manifest-path rust/Cargo.toml -p tqsdk-gateway -p tqsdk-node --offline
fi

FIXTURE="$ROOT/build/tqsdk-phase1-fixture-gw"
CPP_NODE="$ROOT/build/tqsdk-node"
RUST_GW="$ROOT/rust/target/debug/tqsdk-gw-rs"
for binary in "$FIXTURE" "$CPP_NODE" "$RUST_GW"; do
    [ -x "$binary" ] || { echo "missing binary: $binary" >&2; exit 2; }
done

write_node() {
    local path=$1 gw_port=$2 node_port=$3 name=$4
    cat > "$path" <<EOF
primary_account = "default"
[[accounts]]
id = "default"
ipc = "gw-a"
[ipc.gw-a]
name = "$name"
transport = "tcp"
tcp_host = "127.0.0.1"
tcp_port = $gw_port
encoding = "msgpack"
handshake_timeout_ms = 5000
heartbeat_interval_ms = 5000
heartbeat_timeout_ms = 15000
[serve]
bind = "127.0.0.1"
port = $node_port
symbols = ["SHFE.rb2701"]
[serve.ws]
path = "/stream"
heartbeat_interval_ms = 30000
max_clients = 16
max_queue = 1024
max_queue_bytes = 16777216
slow_consumer_close_after = 2048
binary = false
[cache]
file = "$DIR/$name-cache.sqlite3"
[cache.kline]
enabled = false
[cache.tick]
enabled = false
[cache.instruments]
enabled = false
[cache.continuous]
enabled = false
[audit]
enabled = false
[runtime]
threads = 2
EOF
}

write_node "$DIR/cpp-node.toml" "$CPP_GW_PORT" "$CPP_PORT" cpp-node
write_node "$DIR/rust-node.toml" "$RUST_GW_PORT" "$RUST_PORT" rust-node

cat > "$DIR/rust-gw.toml" <<EOF
[gateway]
ipc = "gw-rs"
[ipc.gw-rs]
name = "gw-rs"
transport = "tcp"
tcp_host = "127.0.0.1"
tcp_port = $RUST_GW_PORT
encoding = "msgpack"
handshake_timeout_ms = 5000
heartbeat_interval_ms = 5000
heartbeat_timeout_ms = 15000
[md]
kind = "mock"
[md.mock]
symbol = "SHFE.rb2701"
price = 3800.0
interval_ms = 200
volume = 42
[td]
kind = "sim"
[td.sim]
initial_balance = 1000000.0
[td.sim.specs."SHFE.rb2701"]
volume_multiple = 10.0
price_tick = 1.0
margin_rate = 0.1
[td.sim.last_prices]
"SHFE.rb2701" = 3800.0
[runtime]
threads = 2
EOF

"$FIXTURE" --port "$CPP_GW_PORT" --symbol SHFE.rb2701 --price 3800 --interval-ms 200 --no-order \
    > "$DIR/cpp-gw.log" 2>&1 &
PIDS+=("$!")
"$RUST_GW" -c "$DIR/rust-gw.toml" --log-level info > "$DIR/rust-gw.log" 2>&1 &
PIDS+=("$!")
for port in "$CPP_GW_PORT" "$RUST_GW_PORT"; do
    for _ in $(seq 1 100); do
        (echo > "/dev/tcp/127.0.0.1/$port") >/dev/null 2>&1 && break
        sleep 0.1
    done
done
"$CPP_NODE" -c "$DIR/cpp-node.toml" > "$DIR/cpp-node.log" 2>&1 &
PIDS+=("$!")
"$CPP_NODE" -c "$DIR/rust-node.toml" > "$DIR/rust-node.log" 2>&1 &
PIDS+=("$!")

wait_health() {
    local port=$1
    for _ in $(seq 1 150); do
        curl -fsS "http://127.0.0.1:$port/healthz" >/dev/null 2>&1 && return 0
        sleep 0.1
    done
    echo "healthz timeout on $port" >&2
    return 1
}
wait_ready() {
    local port=$1
    for _ in $(seq 1 200); do
        [ "$(curl -sS -o /dev/null -w '%{http_code}' "http://127.0.0.1:$port/readyz" 2>/dev/null)" = "200" ] && return 0
        sleep 0.1
    done
    echo "readyz timeout on $port" >&2
    return 1
}
wait_health "$CPP_PORT"
wait_health "$RUST_PORT"
wait_ready "$CPP_PORT"
wait_ready "$RUST_PORT"
sleep 0.8

normalize() {
    jq -S 'walk(if type == "object" then del(.elapsed_ms) elif type == "string" then gsub("r[0-9]+"; "<rid>") | gsub("(target|order|algo)-[0-9]+"; "<task>") else . end)'
}
request() {
    local port=$1 method=$2 path=$3 body=${4-}
    if [ -n "$body" ]; then
        curl -sS -o "$DIR/body" -w '%{http_code}' -X "$method" \
            "http://127.0.0.1:$port$path" -H 'Content-Type: application/json' -d "$body"
    else
        curl -sS -o "$DIR/body" -w '%{http_code}' -X "$method" "http://127.0.0.1:$port$path"
    fi
}
compare_get() {
    local path=$1 cs rs
    cs=$(request "$CPP_PORT" GET "$path"); cp "$DIR/body" "$DIR/cpp.body"
    rs=$(request "$RUST_PORT" GET "$path"); cp "$DIR/body" "$DIR/rust.body"
    if [ "$cs" != "$rs" ] || ! diff -u <(normalize < "$DIR/cpp.body") <(normalize < "$DIR/rust.body") > "$DIR/diff"; then
        echo "READ mismatch GET $path (cpp=$cs rust=$rs)" >&2
        cat "$DIR/diff" >&2 || true
        return 1
    fi
    echo "REST exact: GET $path"
}
compare_write() {
    local method=$1 path=$2 body=${3-} cs rs
    cs=$(request "$CPP_PORT" "$method" "$path" "$body"); cp "$DIR/body" "$DIR/cpp.body"
    rs=$(request "$RUST_PORT" "$method" "$path" "$body"); cp "$DIR/body" "$DIR/rust.body"
    if [ "$cs" != "$rs" ] || ! diff -u <(normalize < "$DIR/cpp.body") <(normalize < "$DIR/rust.body") > "$DIR/diff"; then
        echo "WRITE mismatch $method $path (cpp=$cs rust=$rs)" >&2
        cat "$DIR/diff" >&2 || true
        return 1
    fi
    echo "REST exact: $method $path"
}
compare_id_write() {
    local method=$1 cpp_path=$2 rust_path=$3 cs rs
    cs=$(request "$CPP_PORT" "$method" "$cpp_path"); cp "$DIR/body" "$DIR/cpp.body"
    rs=$(request "$RUST_PORT" "$method" "$rust_path"); cp "$DIR/body" "$DIR/rust.body"
    if [ "$cs" != "$rs" ] || ! diff -u <(normalize < "$DIR/cpp.body") <(normalize < "$DIR/rust.body") > "$DIR/diff"; then
        echo "ID WRITE mismatch $method (cpp=$cs rust=$rs)" >&2
        cat "$DIR/diff" >&2 || true
        return 1
    fi
    echo "REST exact: $method <per-node-id>"
}

for path in /healthz /accounts /account /orders /trades /positions /portfolio \
    /trading-snapshot /quote/SHFE.rb2701 '/quotes?symbols=SHFE.rb2701' \
    '/ticks/SHFE.rb2701' /tasks /algos /risk/status /transfer/limits; do
    compare_get "$path"
done

compare_write POST /pre-insert \
    '{"instrument_id":"SHFE.rb2701","direction":"BUY","offset":"OPEN","price_type":"LIMIT","limit_price":3000.0,"volume":1}'
compare_write POST /order \
    '{"instrument_id":"SHFE.rb2701","direction":"BUY","offset":"OPEN","price_type":"LIMIT","limit_price":3000.0,"volume":1}'
sleep 0.3
cpp_raw=$(curl -sS "http://127.0.0.1:$CPP_PORT/orders" | jq -r '.orders | keys | map(select(startswith("r"))) | last')
rust_raw=$(curl -sS "http://127.0.0.1:$RUST_PORT/orders" | jq -r '.orders | keys | map(select(startswith("r"))) | last')
compare_get /orders
compare_id_write DELETE "/order/$cpp_raw" "/order/$rust_raw"
sleep 0.3
compare_get /orders

compare_write POST /order \
    '{"instrument_id":"SHFE.rb2701","direction":"BUY","offset":"OPEN","price_type":"ANY","volume":2}'
sleep 0.6
compare_get /positions
compare_get /account
compare_get /trades
compare_write POST /positions/flatten '{"symbol":"SHFE.rb2701"}'
sleep 0.6
compare_get /positions

compare_write POST /risk/rules \
    '{"type":"OPEN_COUNT_LIMIT","limit":0,"symbols":["SHFE.rb2701"]}'
compare_write POST /order \
    '{"instrument_id":"SHFE.rb2701","direction":"BUY","offset":"OPEN","price_type":"ANY","volume":1}'
compare_write DELETE /risk/rules

python3 "$ROOT/tools/phase1_parity/ws_compare.py" "$CPP_PORT" "$RUST_PORT" "$DIR/ws.json"
echo "WS snapshot: exact"
echo "phase3 parity: OK ($DIR)"
