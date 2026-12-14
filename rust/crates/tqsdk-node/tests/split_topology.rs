#![cfg(unix)]

use std::collections::BTreeMap;
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use serde_json::{Value, json};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tqsdk_catalog::Catalog;
use tqsdk_gateway::config::{
    GatewayIpcConfig, LoadedGatewayConfig, MdRuntimeConfig, MockMdFile, SimSpecFile, SimTdFile,
    TdRuntimeConfig,
};
use tqsdk_ipc::{FrameEncoding, Transport};
use tqsdk_node::config;
use tqsdk_node::manager::NodeManager;

fn temp_root(name: &str) -> PathBuf {
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .expect("clock")
        .as_nanos();
    let root =
        std::env::temp_dir().join(format!("tqsdk-split-{name}-{}-{stamp}", std::process::id()));
    std::fs::create_dir_all(&root).expect("temp root");
    root
}

fn free_port() -> u16 {
    let listener = std::net::TcpListener::bind("127.0.0.1:0").expect("bind free port");
    listener.local_addr().expect("addr").port()
}

fn uds_gateway_config(
    socket: &Path,
    id: &str,
    controller_id: &str,
    md: Option<MockMdFile>,
    balance: Option<f64>,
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
    LoadedGatewayConfig {
        ipc: GatewayIpcConfig {
            name: id.to_string(),
            transport: Transport::Uds {
                socket: socket.to_path_buf(),
            },
            encoding: FrameEncoding::MessagePack,
            handshake_timeout: Duration::from_secs(5),
            heartbeat_interval: Duration::from_millis(200),
            heartbeat_timeout: Duration::from_secs(3),
            tls: None,
        },
        md: match md {
            Some(mock) => MdRuntimeConfig::Mock(mock),
            None => MdRuntimeConfig::None,
        },
        td: match balance {
            Some(initial_balance) => TdRuntimeConfig::Sim(SimTdFile {
                initial_balance,
                specs: specs.clone(),
                last_prices: last_prices.clone(),
            }),
            None => TdRuntimeConfig::None,
        },
        threads: 1,
        source: PathBuf::from(id),
        gateway_id: id.to_string(),
        required_controller_id: controller_id.to_string(),
    }
}

async fn wait_socket(path: &Path) {
    for _ in 0..200 {
        if path.exists() {
            return;
        }
        tokio::time::sleep(Duration::from_millis(20)).await;
    }
    panic!("socket {} did not appear", path.display());
}

async fn http(
    addr: std::net::SocketAddr,
    method: &str,
    path: &str,
    token: Option<&str>,
    body: Option<&Value>,
) -> (u16, Value) {
    let mut stream = TcpStream::connect(addr).await.expect("connect");
    let payload = body.map(Value::to_string).unwrap_or_default();
    let mut request =
        format!("{method} {path} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n");
    if let Some(token) = token {
        request.push_str(&format!("x-tqsdk-admin-token: {token}\r\n"));
    }
    if body.is_some() {
        request.push_str("Content-Type: application/json\r\n");
        request.push_str(&format!("Content-Length: {}\r\n", payload.len()));
    }
    request.push_str("\r\n");
    stream.write_all(request.as_bytes()).await.expect("write");
    if body.is_some() {
        stream
            .write_all(payload.as_bytes())
            .await
            .expect("write body");
    }
    let mut response = Vec::new();
    stream.read_to_end(&mut response).await.expect("read");
    let text = String::from_utf8_lossy(&response).to_string();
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

async fn wait_ready(addr: std::net::SocketAddr, account: &str) {
    for _ in 0..300 {
        let (status, body) = http(
            addr,
            "GET",
            &format!("/readyz?account={account}"),
            None,
            None,
        )
        .await;
        if status == 200 && body["ready"] == true {
            return;
        }
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
    panic!("account {account} did not become ready");
}

async fn wait_json<F>(addr: std::net::SocketAddr, path: &str, predicate: F) -> Value
where
    F: Fn(&Value) -> bool,
{
    for _ in 0..300 {
        let (status, body) = http(addr, "GET", path, None, None).await;
        if status == 200 && predicate(&body) {
            return body;
        }
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
    panic!("condition for {path} not met");
}

#[tokio::test]
async fn shared_md_and_multiple_td_gateways_route_independently() {
    let root = temp_root("shared-md");
    let controller = "node-split-test";
    let md_socket = root.join("md.sock");
    let td_a_socket = root.join("td-a.sock");
    let td_b_socket = root.join("td-b.sock");
    let md_config = uds_gateway_config(
        &md_socket,
        "md-main",
        controller,
        Some(MockMdFile {
            symbol: "SHFE.rb2701".to_string(),
            price: 3800.0,
            interval_ms: 40,
            volume: 42,
        }),
        None,
    );
    let td_a_config = uds_gateway_config(&td_a_socket, "td-a", controller, None, Some(1_000_000.0));
    let td_b_config = uds_gateway_config(&td_b_socket, "td-b", controller, None, Some(2_000_000.0));
    let gw_md = tokio::spawn(tqsdk_gateway::server::run(md_config));
    let gw_a = tokio::spawn(tqsdk_gateway::server::run(td_a_config));
    let gw_b = tokio::spawn(tqsdk_gateway::server::run(td_b_config));
    wait_socket(&md_socket).await;
    wait_socket(&td_a_socket).await;
    wait_socket(&td_b_socket).await;

    let admin_port = free_port();
    let node_config = root.join("node.toml");
    std::fs::write(
        &node_config,
        format!(
            r#"
primary_account = "acct-a"
[manager]
enabled = true
registry_file = "{registry}"
controller_id = "{controller}"
shared_md_gateway = "md-main"
[serve]
bind = "127.0.0.1"
port = 0
symbols = ["SHFE.rb2701"]
[admin]
enabled = true
bind = "127.0.0.1"
port = {admin_port}
token = "admin-secret"
[[gateways]]
id = "md-main"
role = "md"
ownership = "external"
endpoint = "uds://{md}"
[[gateways]]
id = "td-a"
role = "td"
ownership = "external"
endpoint = "uds://{td_a}"
[[gateways]]
id = "td-b"
role = "td"
ownership = "external"
endpoint = "uds://{td_b}"
[[accounts]]
id = "acct-a"
td_gateway = "td-a"
label = "Account A"
[[accounts]]
id = "acct-b"
td_gateway = "td-b"
label = "Account B"
"#,
            registry = root.join("registry.json").display(),
            md = md_socket.display(),
            td_a = td_a_socket.display(),
            td_b = td_b_socket.display(),
        ),
    )
    .expect("write node config");
    let loaded = config::load(&node_config).expect("load node config");
    assert!(loaded.manager.enabled);
    assert_eq!(loaded.manager.controller_id, controller);
    let admin_config = loaded.admin.clone();
    let manager = NodeManager::start(loaded).await.expect("start manager");

    let listener = TcpListener::bind("127.0.0.1:0").await.expect("bind");
    let addr = listener.local_addr().expect("addr");
    let serve_actor = manager.router();
    let serve_task =
        tokio::spawn(async move { tqsdk_serve::serve_listener(serve_actor, listener).await });
    let catalog = Catalog::new(Default::default());
    let admin_manager = manager.clone();
    let admin_task = tokio::spawn(async move {
        tqsdk_node::admin::serve_admin(
            admin_manager,
            catalog,
            &admin_config,
            std::future::pending::<()>(),
        )
        .await
    });
    let admin_addr: std::net::SocketAddr = format!("127.0.0.1:{admin_port}").parse().expect("addr");
    for _ in 0..200 {
        if TcpStream::connect(admin_addr).await.is_ok() {
            break;
        }
        tokio::time::sleep(Duration::from_millis(20)).await;
    }

    wait_ready(addr, "acct-a").await;
    wait_ready(addr, "acct-b").await;

    let quote_a = wait_json(addr, "/quote/SHFE.rb2701?account=acct-a", |body| {
        body["last_price"] == 3800.0
    })
    .await;
    let quote_b = wait_json(addr, "/quote/SHFE.rb2701?account=acct-b", |body| {
        body["last_price"] == 3800.0
    })
    .await;
    assert_eq!(quote_a["last_price"], 3800.0);
    assert_eq!(quote_b["last_price"], 3800.0);

    let (_, account_a) = http(addr, "GET", "/account?account=acct-a", None, None).await;
    let (_, account_b) = http(addr, "GET", "/account?account=acct-b", None, None).await;
    assert_eq!(account_a["balance"], 1_000_000.0);
    assert_eq!(account_b["balance"], 2_000_000.0);

    // Admin API requires token and reports both accounts/gateways.
    let (status, _) = http(admin_addr, "GET", "/admin/accounts", None, None).await;
    assert_eq!(status, 401);
    let (status, accounts) = http(
        admin_addr,
        "GET",
        "/admin/accounts",
        Some("admin-secret"),
        None,
    )
    .await;
    assert_eq!(status, 200, "{accounts}");
    assert_eq!(accounts["default"], "acct-a");
    assert_eq!(accounts["accounts"].as_array().map(Vec::len), Some(2));

    // Dynamic account add with embedded external gateway.
    let td_c_socket = root.join("td-c.sock");
    let td_c_config = uds_gateway_config(&td_c_socket, "td-c", controller, None, Some(3_000_000.0));
    let gw_c = tokio::spawn(tqsdk_gateway::server::run(td_c_config));
    wait_socket(&td_c_socket).await;
    let create_account = json!({
        "id": "acct-c",
        "label": "Account C",
        "td_gateway": "td-c",
        "gateway": {
            "mode": "external",
            "id": "td-c",
            "role": "td",
            "endpoint": format!("uds://{}", td_c_socket.display())
        }
    });
    let (status, created) = http(
        admin_addr,
        "POST",
        "/admin/accounts",
        Some("admin-secret"),
        Some(&create_account),
    )
    .await;
    assert_eq!(status, 200, "{created}");
    assert_eq!(created["id"], "acct-c");
    wait_ready(addr, "acct-c").await;
    let (_, account_c) = http(addr, "GET", "/account?account=acct-c", None, None).await;
    assert_eq!(account_c["balance"], 3_000_000.0);

    // The same TD gateway cannot be bound twice.
    let duplicate = json!({"id": "acct-duplicate", "td_gateway": "td-c"});
    let (status, error) = http(
        admin_addr,
        "POST",
        "/admin/accounts",
        Some("admin-secret"),
        Some(&duplicate),
    )
    .await;
    assert_eq!(status, 409, "{error}");

    // Remove the dynamic account and verify routing no longer exposes it.
    let (status, deleted) = http(
        admin_addr,
        "DELETE",
        "/admin/accounts/acct-c?force=true",
        Some("admin-secret"),
        None,
    )
    .await;
    assert_eq!(status, 200, "{deleted}");
    let (status, _) = http(addr, "GET", "/accounts?account=acct-c", None, None).await;
    assert_eq!(status, 404);

    // Registry persisted without any CTP secrets (only descriptors here).
    let registry_text = std::fs::read_to_string(root.join("registry.json")).expect("registry");
    assert!(registry_text.contains("acct-a"));
    assert!(!registry_text.contains("admin-secret"));

    admin_task.abort();
    serve_task.abort();
    gw_md.abort();
    gw_a.abort();
    gw_b.abort();
    gw_c.abort();
    let _ = manager.shutdown().await;
}
