#!/usr/bin/env bash
#
# Phase 1 dual-run parity: C++ node and Rust node against the same fixture
# gateway (MockMd + SimTd), then diff the read-only REST/WS surface.
#
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

GW_PORT="${TQSDK_PARITY_GW_PORT:-14331}"
CPP_PORT="${TQSDK_PARITY_CPP_PORT:-18091}"
RUST_PORT="${TQSDK_PARITY_RUST_PORT:-18092}"
DIR="$(mktemp -d "$ROOT/run/phase1-parity.XXXXXX")"
FIXTURE_PID=""
CPP_PID=""
RUST_PID=""

cleanup() {
    local status=$?
    for pid in "$RUST_PID" "$CPP_PID" "$FIXTURE_PID"; do
        if [ -n "$pid" ]; then
            kill "$pid" 2>/dev/null || true
        fi
    done
    if [ "$status" -ne 0 ]; then
        echo "parity logs: $DIR" >&2
        for log in fixture.log cpp-node.log rust-node.log; do
            if [ -f "$DIR/$log" ]; then
                echo "--- $log ---" >&2
                tail -30 "$DIR/$log" >&2 || true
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
    if [ ! -x "$binary" ]; then
        echo "missing binary: $binary (run without TQSDK_SKIP_BUILD=1)" >&2
        exit 2
    fi
done

cat > "$DIR/gw.toml" <<EOF
[ipc.gw-a]
name = "fixture-gw"
transport = "tcp"
tcp_host = "127.0.0.1"
tcp_port = $GW_PORT
encoding = "msgpack"
handshake_timeout_ms = 5000
heartbeat_interval_ms = 5000
heartbeat_timeout_ms = 15000
EOF

cat > "$DIR/node-cpp.toml" <<EOF
primary_account = "default"

[[accounts]]
id = "default"
ipc = "gw-a"

[ipc.gw-a]
name = "cpp-node"
transport = "tcp"
tcp_host = "127.0.0.1"
tcp_port = $GW_PORT
encoding = "msgpack"
handshake_timeout_ms = 5000
heartbeat_interval_ms = 5000
heartbeat_timeout_ms = 15000

[serve]
bind = "127.0.0.1"
port = $CPP_PORT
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
file = "$DIR/cpp-market-cache.sqlite3"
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

cat > "$DIR/node-rust.toml" <<EOF
primary_account = "default"

[[accounts]]
id = "default"
ipc = "gw-a"

[ipc.gw-a]
name = "rust-node"
transport = "tcp"
tcp_host = "127.0.0.1"
tcp_port = $GW_PORT
encoding = "msgpack"
handshake_timeout_ms = 5000
heartbeat_interval_ms = 5000
heartbeat_timeout_ms = 15000

[serve]
bind = "127.0.0.1"
port = $RUST_PORT
symbols = ["SHFE.rb2701"]

[serve.ws]
path = "/stream"
heartbeat_interval_ms = 30000
max_clients = 16
max_queue = 1024
max_queue_bytes = 16777216
slow_consumer_close_after = 2048
binary = false

[runtime]
threads = 2
EOF

"$FIXTURE" --port "$GW_PORT" --symbol SHFE.rb2701 --price 3800 --interval-ms 200 \
    > "$DIR/fixture.log" 2>&1 &
FIXTURE_PID=$!

for _ in $(seq 1 100); do
    if (echo > "/dev/tcp/127.0.0.1/$GW_PORT") >/dev/null 2>&1; then
        break
    fi
    sleep 0.1
done

"$CPP_NODE" -c "$DIR/node-cpp.toml" > "$DIR/cpp-node.log" 2>&1 &
CPP_PID=$!
"$RUST_NODE" -c "$DIR/node-rust.toml" --log-level info > "$DIR/rust-node.log" 2>&1 &
RUST_PID=$!

wait_health() {
    local port=$1
    for _ in $(seq 1 150); do
        if curl -fsS "http://127.0.0.1:$port/healthz" >/dev/null 2>&1; then
            return 0
        fi
        sleep 0.1
    done
    echo "healthz timeout on port $port" >&2
    return 1
}

wait_ready() {
    local port=$1
    for _ in $(seq 1 200); do
        if [ "$(curl -sS -o /dev/null -w '%{http_code}' "http://127.0.0.1:$port/readyz" 2>/dev/null)" = "200" ]; then
            return 0
        fi
        sleep 0.1
    done
    echo "readyz timeout on port $port" >&2
    return 1
}

wait_health "$CPP_PORT"
wait_health "$RUST_PORT"
wait_ready "$CPP_PORT"
wait_ready "$RUST_PORT"

# The fixture injects exactly one SimTd fill ~800ms after startup. Wait for
# both nodes to expose the same terminal order before diffing account/portfolio.
for _ in $(seq 1 100); do
    cpp_order="$(curl -fsS "http://127.0.0.1:$CPP_PORT/orders" 2>/dev/null | jq -r '.orders["fixture-order-1"].status // empty' 2>/dev/null || true)"
    rust_order="$(curl -fsS "http://127.0.0.1:$RUST_PORT/orders" 2>/dev/null | jq -r '.orders["fixture-order-1"].status // empty' 2>/dev/null || true)"
    if [ "$cpp_order" = "FINISHED" ] && [ "$rust_order" = "FINISHED" ]; then
        break
    fi
    sleep 0.1
done
sleep 0.2

compare_exact() {
    local path=$1
    local cpp_status rust_status cpp rust
    cpp_status="$(curl -sS -o "$DIR/cpp.body" -w '%{http_code}' "http://127.0.0.1:$CPP_PORT$path")"
    rust_status="$(curl -sS -o "$DIR/rust.body" -w '%{http_code}' "http://127.0.0.1:$RUST_PORT$path")"
    if [ "$cpp_status" != "$rust_status" ]; then
        echo "REST status mismatch: $path (cpp=$cpp_status rust=$rust_status)" >&2
        return 1
    fi
    cpp="$(jq -S . < "$DIR/cpp.body")"
    rust="$(jq -S . < "$DIR/rust.body")"
    if [ "$cpp" != "$rust" ]; then
        echo "REST mismatch: $path (status $cpp_status)" >&2
        diff -u <(printf '%s\n' "$cpp") <(printf '%s\n' "$rust") >&2 || true
        return 1
    fi
    echo "REST exact: $path"
}

compare_shape() {
    local path=$1
    local cpp_status rust_status cpp rust
    cpp_status="$(curl -sS -o "$DIR/cpp.body" -w '%{http_code}' "http://127.0.0.1:$CPP_PORT$path")"
    rust_status="$(curl -sS -o "$DIR/rust.body" -w '%{http_code}' "http://127.0.0.1:$RUST_PORT$path")"
    if [ "$cpp_status" != "$rust_status" ]; then
        echo "REST status mismatch: $path (cpp=$cpp_status rust=$rust_status)" >&2
        return 1
    fi
    cpp="$(jq -S '[paths | map(tostring) | join(".")] | sort' < "$DIR/cpp.body")"
    rust="$(jq -S '[paths | map(tostring) | join(".")] | sort' < "$DIR/rust.body")"
    if [ "$cpp" != "$rust" ]; then
        echo "REST shape mismatch: $path" >&2
        diff -u <(printf '%s\n' "$cpp") <(printf '%s\n' "$rust") >&2 || true
        return 1
    fi
    echo "REST shape: $path"
}

compare_exact "/healthz"
compare_exact "/accounts"
compare_exact "/account"
compare_exact "/orders"
compare_exact "/trades"
compare_exact "/positions"
compare_exact "/portfolio"
compare_exact "/trading-snapshot"
compare_exact "/quote/SHFE.rb2701"
compare_exact "/quotes?symbols=SHFE.rb2701"
compare_exact "/ticks/SHFE.rb2701"
compare_exact "/kline-cache/status"
compare_exact "/tick-cache/status"
compare_exact "/tasks"
compare_exact "/algos"
compare_exact "/risk/status"
compare_exact "/transfer/limits"
compare_exact "/account?account=missing"
compare_exact "/orders?account=missing"
compare_exact "/settlement?account=missing"
compare_exact "/quote/SHFE.rb2701?account=missing"
compare_exact "/stream"

compare_shape "/readyz"
compare_shape "/metrics"
compare_shape "/trading-status"
compare_shape "/holiday/status"

python3 "$ROOT/tools/phase1_parity/ws_compare.py" "$CPP_PORT" "$RUST_PORT" "$DIR/ws.json"
echo "WS snapshot: exact"

echo "phase1 parity: OK ($DIR)"
