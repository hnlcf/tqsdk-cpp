#![cfg(unix)]

use std::collections::BTreeMap;
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use serde_json::Value;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tqsdk_gateway::config::{
    GatewayIpcConfig, LoadedGatewayConfig, MdRuntimeConfig, SimSpecFile, SimTdFile, TdRuntimeConfig,
};
use tqsdk_ipc::{FrameEncoding, TlsOptions, Transport};
use tqsdk_node::config;
use tqsdk_node::manager::NodeManager;

// Both tests allocate a free gateway TCP port and start a real TLS listener.
// Serialize them so the ephemeral port handshake cannot race across tests.
static TLS_TEST_SERIAL: tokio::sync::Mutex<()> = tokio::sync::Mutex::const_new(());

fn temp_root(name: &str) -> PathBuf {
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .expect("clock")
        .as_nanos();
    let root = std::env::temp_dir().join(format!(
        "tqsdk-remote-tls-{name}-{}-{stamp}",
        std::process::id()
    ));
    std::fs::create_dir_all(&root).expect("temp");
    root
}

fn fixture(name: &str) -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../tqsdk-ipc/tests/fixtures/tls")
        .join(name)
}

fn free_port() -> u16 {
    let listener = std::net::TcpListener::bind("127.0.0.1:0").expect("free port");
    listener.local_addr().expect("addr").port()
}

async fn http(addr: std::net::SocketAddr, path: &str) -> (u16, Value) {
    let mut stream = TcpStream::connect(addr).await.expect("connect");
    let request = format!("GET {path} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
    stream.write_all(request.as_bytes()).await.expect("write");
    let mut response = Vec::new();
    stream.read_to_end(&mut response).await.expect("read");
    let text = String::from_utf8_lossy(&response);
    let (head, body) = text.split_once("\r\n\r\n").unwrap_or(("", ""));
    let status = head
        .split_whitespace()
        .nth(1)
        .and_then(|value| value.parse().ok())
        .unwrap_or(0);
    (
        status,
        serde_json::from_str(body).unwrap_or_else(|_| Value::String(body.to_string())),
    )
}

fn tls_gateway_config(
    port: u16,
    gateway_id: &str,
    controller: &str,
    balance: f64,
) -> LoadedGatewayConfig {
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
    last_prices.insert("SHFE.rb2701".to_string(), 3800.0);
    let server_tls = TlsOptions {
        ca_file: fixture("ca.pem"),
        cert_file: fixture("server.pem"),
        key_file: fixture("server.key"),
        server_name: "localhost".to_string(),
        verify_peer: true,
        require_client_cert: true,
    };
    LoadedGatewayConfig {
        ipc: GatewayIpcConfig {
            name: gateway_id.to_string(),
            transport: Transport::Tcp {
                host: "127.0.0.1".to_string(),
                port,
            },
            encoding: FrameEncoding::MessagePack,
            handshake_timeout: Duration::from_secs(5),
            heartbeat_interval: Duration::from_millis(200),
            heartbeat_timeout: Duration::from_secs(3),
            tls: Some(server_tls),
        },
        md: MdRuntimeConfig::None,
        td: TdRuntimeConfig::Sim(SimTdFile {
            initial_balance: balance,
            specs,
            last_prices,
        }),
        threads: 1,
        source: PathBuf::from(gateway_id),
        gateway_id: gateway_id.to_string(),
        required_controller_id: controller.to_string(),
    }
}

fn write_node_config(root: &Path, port: u16, controller: &str, registry_name: &str) -> PathBuf {
    let path = root.join(format!("node-{controller}.toml"));
    std::fs::write(
        &path,
        format!(
            r#"
primary_account = "acct"
[manager]
enabled = true
registry_file = "{registry}"
controller_id = "{controller}"
[serve]
bind = "127.0.0.1"
port = 0
symbols = ["SHFE.rb2701"]
[[gateways]]
id = "td-remote"
role = "td"
ownership = "external"
endpoint = "tcp://localhost:{port}"
[gateways.tls]
ca_file = "{ca}"
cert_file = "{cert}"
key_file = "{key}"
server_name = "localhost"
verify_peer = true
[[accounts]]
id = "acct"
td_gateway = "td-remote"
"#,
            registry = root.join(registry_name).display(),
            ca = fixture("ca.pem").display(),
            cert = fixture("client.pem").display(),
            key = fixture("client.key").display(),
        ),
    )
    .expect("write config");
    path
}

#[tokio::test]
async fn remote_tls_td_gateway_requires_matching_controller_identity() {
    let _serial = TLS_TEST_SERIAL.lock().await;
    let root = temp_root("controller");
    let port = free_port();
    let gw = tokio::spawn(tqsdk_gateway::server::run(tls_gateway_config(
        port,
        "td-remote",
        "node-remote",
        1_500_000.0,
    )));
    // Wait for the TLS listener to accept.
    for _ in 0..100 {
        if TcpStream::connect(("127.0.0.1", port)).await.is_ok() {
            break;
        }
        tokio::time::sleep(Duration::from_millis(20)).await;
    }

    let config_path = write_node_config(&root, port, "node-remote", "registry-a.json");
    let loaded = config::load(&config_path).expect("load node config");
    let manager = NodeManager::start(loaded).await.expect("start manager");
    let listener = TcpListener::bind("127.0.0.1:0").await.expect("bind");
    let addr = listener.local_addr().expect("addr");
    let router = manager.router();
    let serve_task =
        tokio::spawn(async move { tqsdk_serve::serve_listener(router, listener).await });
    let mut balance = None;
    for _ in 0..300 {
        let (status, body) = http(addr, "/account?account=acct").await;
        if status == 200 && body.get("balance").and_then(Value::as_f64).is_some() {
            balance = body.get("balance").and_then(Value::as_f64);
            break;
        }
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
    assert_eq!(balance, Some(1_500_000.0), "remote TLS TD snapshot failed");

    serve_task.abort();
    manager.shutdown().await;
    tokio::time::sleep(Duration::from_millis(200)).await;

    // A node with the wrong controller identity must be rejected by the
    // gateway and never receive the trading snapshot.
    let wrong_path = write_node_config(&root, port, "node-intruder", "registry-b.json");
    let wrong_loaded = config::load(&wrong_path).expect("load wrong config");
    let wrong_manager = NodeManager::start(wrong_loaded)
        .await
        .expect("start wrong manager");
    let listener = TcpListener::bind("127.0.0.1:0").await.expect("bind");
    let wrong_addr = listener.local_addr().expect("addr");
    let wrong_router = wrong_manager.router();
    let wrong_serve =
        tokio::spawn(async move { tqsdk_serve::serve_listener(wrong_router, listener).await });
    tokio::time::sleep(Duration::from_millis(700)).await;
    let (status, body) = http(wrong_addr, "/account?account=acct").await;
    assert_eq!(status, 200);
    assert!(
        body.get("balance").and_then(Value::as_f64).is_none(),
        "wrong controller must not receive trading state: {body}"
    );
    wrong_serve.abort();
    wrong_manager.shutdown().await;
    gw.abort();
}

#[tokio::test]
async fn trading_gateway_enforces_single_controller_lease() {
    let _serial = TLS_TEST_SERIAL.lock().await;
    let root = temp_root("lease");
    let port = free_port();
    let gw = tokio::spawn(tqsdk_gateway::server::run(tls_gateway_config(
        port,
        "td-remote",
        "",
        2_200_000.0,
    )));
    for _ in 0..100 {
        if TcpStream::connect(("127.0.0.1", port)).await.is_ok() {
            break;
        }
        tokio::time::sleep(Duration::from_millis(20)).await;
    }
    let config_a = write_node_config(&root, port, "node-a", "registry-a.json");
    let loaded_a = config::load(&config_a).expect("load a");
    let manager_a = NodeManager::start(loaded_a).await.expect("manager a");
    let listener = TcpListener::bind("127.0.0.1:0").await.expect("bind");
    let addr_a = listener.local_addr().expect("addr");
    let router_a = manager_a.router();
    let serve_a =
        tokio::spawn(async move { tqsdk_serve::serve_listener(router_a, listener).await });
    let mut balance = None;
    for _ in 0..300 {
        let (status, body) = http(addr_a, "/account?account=acct").await;
        if status == 200 {
            balance = body.get("balance").and_then(Value::as_f64);
            if balance.is_some() {
                break;
            }
        }
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
    assert_eq!(balance, Some(2_200_000.0));

    let config_b = write_node_config(&root, port, "node-b", "registry-b.json");
    let loaded_b = config::load(&config_b).expect("load b");
    let manager_b = NodeManager::start(loaded_b).await.expect("manager b");
    let listener = TcpListener::bind("127.0.0.1:0").await.expect("bind");
    let addr_b = listener.local_addr().expect("addr");
    let router_b = manager_b.router();
    let serve_b =
        tokio::spawn(async move { tqsdk_serve::serve_listener(router_b, listener).await });
    tokio::time::sleep(Duration::from_millis(700)).await;
    let (_, body_b) = http(addr_b, "/account?account=acct").await;
    assert!(
        body_b.get("balance").and_then(Value::as_f64).is_none(),
        "second controller must be denied by lease: {body_b}"
    );
    let (_, body_a) = http(addr_a, "/account?account=acct").await;
    assert_eq!(
        body_a.get("balance").and_then(Value::as_f64),
        Some(2_200_000.0)
    );

    serve_b.abort();
    manager_b.shutdown().await;
    serve_a.abort();
    manager_a.shutdown().await;
    gw.abort();
}
