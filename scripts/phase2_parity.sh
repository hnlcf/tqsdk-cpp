#!/usr/bin/env bash
#
# Phase 2 dual-run parity: two deterministic fixture gateways, one C++ node and
# one Rust node, then compare read models plus the trading write surface.
#
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

CPP_GW="${TQSDK_PHASE2_CPP_GW_PORT:-14341}"
RUST_GW="${TQSDK_PHASE2_RUST_GW_PORT:-14342}"
CPP_PORT="${TQSDK_PHASE2_CPP_PORT:-18093}"
RUST_PORT="${TQSDK_PHASE2_RUST_PORT:-18094}"
DIR="$(mktemp -d "$ROOT/run/phase2-parity.XXXXXX")"
PIDS=()

cleanup() {
    local status=$?
    for pid in "${PIDS[@]}"; do
        kill "$pid" 2>/dev/null || true
    done
    if [ "$status" -ne 0 ]; then
        echo "phase2 parity logs: $DIR" >&2
        for log in cpp-gw.log rust-gw.log cpp-node.log rust-node.log; do
            if [ -f "$DIR/$log" ]; then
                echo "--- $log ---" >&2
                tail -40 "$DIR/$log" >&2 || true
            fi
        done
    fi
    return "$status"
}
trap cleanup EXIT

if [ "${TQSDK_SKIP_BUILD:-0}" != "1" ]; then
    cmake --build build --target tqsdk-phase1-fixture-gw tqsdk-node -j2
    cargo build --manifest-path rust/Cargo.toml -p tqsdk-node --offline
fi

FIXTURE="$ROOT/build/tqsdk-phase1-fixture-gw"
CPP_NODE="$ROOT/build/tqsdk-node"
RUST_NODE="$ROOT/rust/target/debug/tqsdk-node-rs"
for binary in "$FIXTURE" "$CPP_NODE" "$RUST_NODE"; do
    [ -x "$binary" ] || { echo "missing binary: $binary" >&2; exit 2; }
done

write_config() {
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

write_config "$DIR/node-cpp.toml" "$CPP_GW" "$CPP_PORT" cpp-node
write_config "$DIR/node-rust.toml" "$RUST_GW" "$RUST_PORT" rust-node

"$FIXTURE" --port "$CPP_GW" --symbol SHFE.rb2701 --price 3800 --interval-ms 200 \
    > "$DIR/cpp-gw.log" 2>&1 &
PIDS+=("$!")
"$FIXTURE" --port "$RUST_GW" --symbol SHFE.rb2701 --price 3800 --interval-ms 200 \
    > "$DIR/rust-gw.log" 2>&1 &
PIDS+=("$!")

for port in "$CPP_GW" "$RUST_GW"; do
    for _ in $(seq 1 100); do
        (echo > "/dev/tcp/127.0.0.1/$port") >/dev/null 2>&1 && break
        sleep 0.1
    done
done

"$CPP_NODE" -c "$DIR/node-cpp.toml" > "$DIR/cpp-node.log" 2>&1 &
PIDS+=("$!")
"$RUST_NODE" -c "$DIR/node-rust.toml" --log-level info > "$DIR/rust-node.log" 2>&1 &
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
sleep 1.2

normalize() {
    jq -S 'walk(if type == "object" then del(.elapsed_ms) elif type == "string" then gsub("r[0-9]+"; "<rid>") | gsub("(target|order|algo)-[0-9]+"; "<task>") else . end)' 
}

request() {
    local port=$1 method=$2 path=$3 body=${4-}
    if [ -n "$body" ]; then
        curl -sS -o "$DIR/body" -w '%{http_code}' -X "$method" \
            "http://127.0.0.1:$port$path" -H 'Content-Type: application/json' -d "$body"
    else
        curl -sS -o "$DIR/body" -w '%{http_code}' -X "$method" \
            "http://127.0.0.1:$port$path"
    fi
}

compare_get() {
    local path=$1
    local cs rs
    cs=$(request "$CPP_PORT" GET "$path")
    cp "$DIR/body" "$DIR/cpp.body"
    rs=$(request "$RUST_PORT" GET "$path")
    cp "$DIR/body" "$DIR/rust.body"
    if [ "$cs" != "$rs" ]; then
        echo "status mismatch GET $path: cpp=$cs rust=$rs" >&2
        return 1
    fi
    if ! diff -u <(normalize < "$DIR/cpp.body") <(normalize < "$DIR/rust.body") > "$DIR/diff"; then
        echo "body mismatch GET $path" >&2
        cat "$DIR/diff" >&2
        return 1
    fi
    echo "REST exact: GET $path"
}

compare_write() {
    local method=$1 path=$2 body=${3-}
    local cs rs
    cs=$(request "$CPP_PORT" "$method" "$path" "$body")
    cp "$DIR/body" "$DIR/cpp.body"
    rs=$(request "$RUST_PORT" "$method" "$path" "$body")
    cp "$DIR/body" "$DIR/rust.body"
    if [ "$cs" != "$rs" ] || ! diff -u <(normalize < "$DIR/cpp.body") <(normalize < "$DIR/rust.body") > "$DIR/diff"; then
        echo "write mismatch $method $path (cpp=$cs rust=$rs)" >&2
        cat "$DIR/diff" >&2 || true
        return 1
    fi
    echo "REST exact: $method $path"
}

for path in /healthz /accounts /account /orders /trades /positions /portfolio \
    /trading-snapshot /quote/SHFE.rb2701 '/quotes?symbols=SHFE.rb2701' \
    '/ticks/SHFE.rb2701' /kline-cache/status /tick-cache/status /tasks /algos \
    /risk/status /transfer/limits; do
    compare_get "$path"
done

compare_write POST /pre-insert \
    '{"instrument_id":"SHFE.rb2701","direction":"BUY","offset":"OPEN","price_type":"LIMIT","limit_price":3000.0,"volume":1}'

compare_id_write() {
    local method=$1 cpp_path=$2 rust_path=$3
    local cs rs
    cs=$(request "$CPP_PORT" "$method" "$cpp_path")
    cp "$DIR/body" "$DIR/cpp.body"
    rs=$(request "$RUST_PORT" "$method" "$rust_path")
    cp "$DIR/body" "$DIR/rust.body"
    if [ "$cs" != "$rs" ] || ! diff -u <(normalize < "$DIR/cpp.body") <(normalize < "$DIR/rust.body") > "$DIR/diff"; then
        echo "id write mismatch $method $cpp_path / $rust_path (cpp=$cs rust=$rs)" >&2
        cat "$DIR/diff" >&2 || true
        return 1
    fi
    echo "REST exact: $method <per-node-id>"
}

# Limit order: rest, compare, cancel.
compare_write POST /order \
    '{"instrument_id":"SHFE.rb2701","direction":"BUY","offset":"OPEN","price_type":"LIMIT","limit_price":3000.0,"volume":1}'
cpp_raw=$(curl -sS "http://127.0.0.1:$CPP_PORT/orders" | jq -r '.orders | keys | map(select(startswith("r"))) | last')
rust_raw=$(curl -sS "http://127.0.0.1:$RUST_PORT/orders" | jq -r '.orders | keys | map(select(startswith("r"))) | last')
compare_get /orders
compare_id_write DELETE "/order/$cpp_raw" "/order/$rust_raw"
sleep 0.5
compare_get /orders

compare_write POST /order \
    '{"instrument_id":"SHFE.rb2701","direction":"BUY","offset":"OPEN","price_type":"ANY","volume":2}'
sleep 0.8
compare_get /positions
compare_get /account
compare_write POST /positions/flatten '{"symbol":"SHFE.rb2701"}'
sleep 0.8
compare_get /positions

compare_write POST /risk/rules \
    '{"type":"OPEN_COUNT_LIMIT","limit":0,"symbols":["SHFE.rb2701"]}'
compare_write POST /order \
    '{"instrument_id":"SHFE.rb2701","direction":"BUY","offset":"OPEN","price_type":"ANY","volume":1}'
compare_write DELETE /risk/rules

compare_write POST /task/target \
    '{"symbol":"SHFE.rb2701","target_volume":1,"mode":"ACTIVE","max_volume":1}'
sleep 0.8
compare_get /positions
compare_get /tasks
cpp_target=$(curl -sS "http://127.0.0.1:$CPP_PORT/tasks" | jq -r '.targets[-1].task_id')
rust_target=$(curl -sS "http://127.0.0.1:$RUST_PORT/tasks" | jq -r '.targets[-1].task_id')
compare_id_write DELETE "/task/target/$cpp_target" "/task/target/$rust_target"

compare_write POST /task/order \
    '{"order":{"instrument_id":"SHFE.rb2701","direction":"BUY","offset":"OPEN","price_type":"ANY","volume":1}}'
sleep 0.8
compare_get /tasks

compare_write POST /algo \
    '{"order":{"instrument_id":"SHFE.rb2701","direction":"SELL","offset":"CLOSE","volume":1},"algo":"ICEBERG","price_mode":"ACTIVE","display_volume":1,"levels":1}'
sleep 0.8
compare_get /algos

python3 "$ROOT/tools/phase1_parity/ws_compare.py" "$CPP_PORT" "$RUST_PORT" "$DIR/ws.json"
echo "WS snapshot: exact"
echo "phase2 parity: OK ($DIR)"
