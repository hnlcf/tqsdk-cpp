#![cfg(unix)]

use std::collections::BTreeMap;
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use serde_json::{Value, json};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tqsdk_gateway::config::{
    GatewayIpcConfig, LoadedGatewayConfig, MdRuntimeConfig, MockMdFile, SimSpecFile, SimTdFile,
    TdRuntimeConfig,
};
use tqsdk_ipc::{FrameEncoding, Transport};
use tqsdk_node::config::IpcRuntimeConfig;
use tqsdk_node::runtime::run_ipc;
use tqsdk_serve::{ActorHandle, ServeSettings, serve_listener};

fn temp_root() -> PathBuf {
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .expect("clock")
        .as_nanos();
    let root =
        std::env::temp_dir().join(format!("tqsdk-node-multi-{}-{stamp}", std::process::id()));
    std::fs::create_dir_all(&root).expect("temp dir");
    root
}

fn gateway_config(socket: &Path, name: &str, price: f64, balance: f64) -> LoadedGatewayConfig {
    let mut specs = BTreeMap::new();
    specs.insert(
        "SHFE.rb2701".to_string(),
        SimSpecFile {
            volume_multiple: 10.0,
            price_tick: 1.0,
            margin_rate: 0.1,
        },
    );
    let mut last_prices = BTreeMap::new();
    last_prices.insert("SHFE.rb2701".to_string(), price);
    LoadedGatewayConfig {
        ipc: GatewayIpcConfig {
            name: name.to_string(),
            transport: Transport::Uds {
                socket: socket.to_path_buf(),
            },
            encoding: FrameEncoding::MessagePack,
            handshake_timeout: Duration::from_secs(5),
            heartbeat_interval: Duration::from_millis(200),
            heartbeat_timeout: Duration::from_secs(3),
            tls: None,
        },
        md: MdRuntimeConfig::Mock(MockMdFile {
            symbol: "SHFE.rb2701".to_string(),
            price,
            interval_ms: 40,
            volume: 42,
        }),
        td: TdRuntimeConfig::Sim(SimTdFile {
            initial_balance: balance,
            specs,
            last_prices,
        }),
        threads: 1,
        source: PathBuf::from(name),
        gateway_id: name.to_string(),
        required_controller_id: String::new(),
    }
}

fn node_ipc(socket: &Path, name: &str) -> IpcRuntimeConfig {
    IpcRuntimeConfig {
        transport: Transport::Uds {
            socket: socket.to_path_buf(),
        },
        encoding: FrameEncoding::MessagePack,
        handshake_timeout: Duration::from_secs(5),
        heartbeat_interval: Duration::from_millis(200),
        heartbeat_timeout: Duration::from_secs(3),
        name: name.to_string(),
        tls: None,
        controller_id: String::new(),
        gateway_id: String::new(),
    }
}

fn settings(account: &str, account_ids: &[&str]) -> ServeSettings {
    ServeSettings {
        account_ids: account_ids.iter().map(ToString::to_string).collect(),
        primary_account: account.to_string(),
        default_account: account.to_string(),
        symbols: vec!["SHFE.rb2701".to_string()],
        archive_url: "http://127.0.0.1:1".to_string(),
        ..ServeSettings::default()
    }
}

async fn http(
    addr: std::net::SocketAddr,
    method: &str,
    path: &str,
    body: Option<&Value>,
) -> (u16, Value) {
    let mut stream = TcpStream::connect(addr).await.expect("connect");
    let payload = body.map(Value::to_string).unwrap_or_default();
    let mut request =
        format!("{method} {path} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n");
    if body.is_some() {
        request.push_str("Content-Type: application/json\r\n");
        request.push_str(&format!("Content-Length: {}\r\n", payload.len()));
    }
    request.push_str("\r\n");
    stream
        .write_all(request.as_bytes())
        .await
        .expect("write request");
    if body.is_some() {
        stream
            .write_all(payload.as_bytes())
            .await
            .expect("write body");
    }
    let mut response = Vec::new();
    stream.read_to_end(&mut response).await.expect("read");
    let text = String::from_utf8_lossy(&response).to_string();
    let (headers, body) = text.split_once("\r\n\r\n").unwrap_or(("", ""));
    let status = headers
        .split_whitespace()
        .nth(1)
        .and_then(|value| value.parse().ok())
        .unwrap_or(0);
    (status, serde_json::from_str(body).unwrap_or(Value::Null))
}

async fn wait_socket(path: &Path) {
    for _ in 0..100 {
        if path.exists() {
            return;
        }
        tokio::time::sleep(Duration::from_millis(20)).await;
    }
    panic!("gateway socket {} did not appear", path.display());
}

async fn wait_ready(addr: std::net::SocketAddr, account: &str) {
    for _ in 0..200 {
        let (status, body) = http(addr, "GET", &format!("/readyz?account={account}"), None).await;
        if status == 200 && body["ready"] == true {
            return;
        }
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
    panic!("account {account} did not become ready");
}

async fn wait_inputs(
    addr: std::net::SocketAddr,
    account: &str,
    path: &str,
    predicate: impl Fn(&Value) -> bool,
) -> Value {
    for _ in 0..200 {
        let (status, body) = http(addr, "GET", &format!("{path}?account={account}"), None).await;
        if status == 200 && predicate(&body) {
            return body;
        }
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
    panic!("condition for {path}?account={account} was not met");
}

#[tokio::test]
async fn two_gateways_route_quotes_accounts_and_orders() {
    let root = temp_root();
    let socket_a = root.join("gw-a.sock");
    let socket_b = root.join("gw-b.sock");

    let gw_a = tokio::spawn(tqsdk_gateway::server::run(gateway_config(
        &socket_a,
        "gw-a",
        3800.0,
        1_000_000.0,
    )));
    let gw_b = tokio::spawn(tqsdk_gateway::server::run(gateway_config(
        &socket_b,
        "gw-b",
        4100.0,
        2_000_000.0,
    )));
    wait_socket(&socket_a).await;
    wait_socket(&socket_b).await;

    let (ipc_a, rx_a) = tqsdk_ipc::channel();
    let (ipc_b, rx_b) = tqsdk_ipc::channel();
    let actor_a = ActorHandle::spawn(settings("a", &["a", "b"]), ipc_a);
    let actor_b = ActorHandle::spawn(settings("b", &["a", "b"]), ipc_b);
    let runtime_a = tokio::spawn(run_ipc(
        node_ipc(&socket_a, "node-a"),
        actor_a.clone(),
        rx_a,
    ));
    let runtime_b = tokio::spawn(run_ipc(
        node_ipc(&socket_b, "node-b"),
        actor_b.clone(),
        rx_b,
    ));

    let mut accounts = BTreeMap::new();
    accounts.insert("a".to_string(), actor_a.clone());
    accounts.insert("b".to_string(), actor_b);
    let router = actor_a.with_accounts(accounts);
    let listener = TcpListener::bind("127.0.0.1:0").await.expect("listener");
    let addr = listener.local_addr().expect("addr");
    let http_task = tokio::spawn(serve_listener(router, listener));

    wait_ready(addr, "a").await;
    wait_ready(addr, "b").await;

    let (status, body) = http(addr, "GET", "/accounts?account=b", None).await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["default"], "b");

    let (status, body) = http(addr, "GET", "/account", None).await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["balance"], 1_000_000.0);

    let (status, body) = http(addr, "GET", "/account?account=b", None).await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["balance"], 2_000_000.0);

    let (status, body) = http(addr, "GET", "/account?account=missing", None).await;
    assert_eq!(status, 404);
    assert_eq!(body["error"], "account not found");

    let quote_a = wait_inputs(addr, "a", "/quote/SHFE.rb2701", |body| {
        body["last_price"] == 3800.0
    })
    .await;
    assert_eq!(quote_a["last_price"], 3800.0);
    let quote_b = wait_inputs(addr, "b", "/quote/SHFE.rb2701", |body| {
        body["last_price"] == 4100.0
    })
    .await;
    assert_eq!(quote_b["last_price"], 4100.0);

    let order = json!({
        "instrument_id": "SHFE.rb2701",
        "direction": "BUY",
        "offset": "OPEN",
        "price_type": "LIMIT",
        "limit_price": 4000.0,
        "volume": 1
    });
    let (status, body) = http(addr, "POST", "/order?account=b", Some(&order)).await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["success"], true, "{body}");
    let order_id = body["order_id"].as_str().expect("order id").to_string();

    let orders_b = wait_inputs(addr, "b", "/orders", |body| {
        body["orders"][&order_id]["status"] == "ALIVE"
    })
    .await;
    assert_eq!(orders_b["orders"][&order_id]["status"], "ALIVE");
    let (status, orders_a) = http(addr, "GET", "/orders?account=a", None).await;
    assert_eq!(status, 200);
    assert!(
        orders_a["orders"]
            .as_object()
            .is_some_and(|orders| orders.is_empty()),
        "{orders_a}"
    );

    let (status, body) = http(
        addr,
        "DELETE",
        &format!("/order/{order_id}?account=b"),
        None,
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["success"], true, "{body}");
    let orders_b = wait_inputs(addr, "b", "/orders", |body| {
        body["orders"][&order_id]["status"] == "FINISHED"
    })
    .await;
    assert_eq!(orders_b["orders"][&order_id]["status"], "FINISHED");

    let target = json!({
        "symbol": "SHFE.rb2701",
        "target_volume": 1,
        "mode": "ACTIVE",
        "max_volume": 1
    });
    let (status, body) = http(addr, "POST", "/task/target?account=b", Some(&target)).await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["account"], "b");
    assert_eq!(body["target_volume"], 1);

    let tasks_b = wait_inputs(addr, "b", "/tasks", |body| {
        body["targets"]
            .as_array()
            .is_some_and(|targets| targets.len() == 1)
    })
    .await;
    assert_eq!(tasks_b["account"], "b");
    assert_eq!(tasks_b["targets"][0]["account"], "b");
    let (status, tasks_a) = http(addr, "GET", "/tasks?account=a", None).await;
    assert_eq!(status, 200);
    assert_eq!(tasks_a["targets"].as_array().map(Vec::len), Some(0));

    let positions_b = wait_inputs(addr, "b", "/positions", |body| {
        body["positions"]["SHFE.rb2701"]["volume_long"] == 1
    })
    .await;
    assert_eq!(positions_b["positions"]["SHFE.rb2701"]["volume_long"], 1);
    let (status, positions_a) = http(addr, "GET", "/positions?account=a", None).await;
    assert_eq!(status, 200);
    assert!(
        positions_a["positions"]
            .as_object()
            .is_some_and(|positions| positions.is_empty()),
        "{positions_a}"
    );

    http_task.abort();
    runtime_a.abort();
    runtime_b.abort();
    gw_a.abort();
    gw_b.abort();
    std::fs::remove_dir_all(root).ok();
}
