#![cfg(unix)]

use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use serde_json::{Value, json};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpStream;
use tqsdk_agent::config::{AgentConfig, AgentTransport};
use tqsdk_agent::{AgentRuntime, server as agent_server};
use tqsdk_catalog::Catalog;
use tqsdk_ipc::TlsOptions;
use tqsdk_node::config;
use tqsdk_node::manager::NodeManager;

fn temp_root(name: &str) -> PathBuf {
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .expect("clock")
        .as_nanos();
    let root = std::env::temp_dir().join(format!(
        "tqsdk-managed-remote-{name}-{}-{stamp}",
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

fn fake_gateway_script(root: &Path) -> PathBuf {
    let path = root.join("fake-gw.sh");
    std::fs::write(
        &path,
        "#!/bin/sh\ntrap 'exit 0' TERM INT\nwhile :; do sleep 0.2; done\n",
    )
    .expect("script");
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(&path, std::fs::Permissions::from_mode(0o755)).expect("chmod");
    }
    path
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
        stream.write_all(payload.as_bytes()).await.expect("body");
    }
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

#[tokio::test]
async fn node_manages_remote_agent_gateway_over_mtls_without_storing_secrets() {
    let root = temp_root("flow");
    let agent_port = free_port();
    let agent_state = root.join("agent-state");
    let server_tls = TlsOptions {
        ca_file: fixture("ca.pem"),
        cert_file: fixture("server.pem"),
        key_file: fixture("server.key"),
        server_name: "localhost".to_string(),
        verify_peer: true,
        require_client_cert: true,
    };
    let agent_config = AgentConfig {
        id: "remote-1".to_string(),
        token: "agent-token".to_string(),
        token_file: None,
        state_dir: agent_state.clone(),
        gateway_bin: fake_gateway_script(&root),
        restart_delay: Duration::from_millis(100),
        log_max_bytes: 1024 * 1024,
        log_keep_files: 2,
        supervision: Default::default(),
        transport: AgentTransport::Tcp(format!("127.0.0.1:{agent_port}")),
        tls: Some(server_tls),
    };
    let agent_runtime = AgentRuntime::start(agent_config).await.expect("agent");
    let agent_runtime_server = agent_runtime.clone();
    let agent_task = tokio::spawn(async move {
        agent_server::serve_agent(agent_runtime_server, std::future::pending::<()>()).await
    });
    // Wait for the TLS agent to accept connections by observing the port.
    for _ in 0..100 {
        if TcpStream::connect(("127.0.0.1", agent_port)).await.is_ok() {
            break;
        }
        tokio::time::sleep(Duration::from_millis(20)).await;
    }

    let admin_port = free_port();
    let node_config = root.join("node.toml");
    std::fs::write(
        &node_config,
        format!(
            r#"
[manager]
enabled = true
registry_file = "{registry}"
controller_id = "node-managed"
[serve]
bind = "127.0.0.1"
port = 0
symbols = ["SHFE.rb2701"]
[admin]
enabled = true
bind = "127.0.0.1"
port = {admin_port}
token = "admin-token"
[[hosts]]
id = "remote-1"
url = "https://localhost:{agent_port}"
token = "agent-token"
[hosts.agent_tls]
ca_file = "{ca}"
cert_file = "{cert}"
key_file = "{key}"
server_name = "localhost"
verify_peer = true
"#,
            registry = root.join("registry.json").display(),
            ca = fixture("ca.pem").display(),
            cert = fixture("client.pem").display(),
            key = fixture("client.key").display(),
        ),
    )
    .expect("write node config");
    let loaded = config::load(&node_config).expect("load node config");
    assert_eq!(loaded.hosts.len(), 1);
    assert!(loaded.hosts[0].agent_tls.is_some());
    let admin_config = loaded.admin.clone();
    let manager = NodeManager::start(loaded).await.expect("manager");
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
    for _ in 0..100 {
        if TcpStream::connect(admin_addr).await.is_ok() {
            break;
        }
        tokio::time::sleep(Duration::from_millis(20)).await;
    }

    let gateway_request = json!({
        "mode": "managed",
        "host": "remote-1",
        "spec": {
            "id": "ctp-a-td",
            "role": "td",
            "td_kind": "ctp",
            "controller_id": "node-managed",
            "ctp": {
                "md_front": "tcp://md.example:1",
                "td_front": "tcp://td.example:2",
                "broker_id": "9999",
                "user_id": "259377",
                "password": "secret-password",
                "auth_code": "secret-auth",
                "app_id": "app"
            }
        }
    });
    let (status, gateway) = http(
        admin_addr,
        "POST",
        "/admin/gateways",
        Some("admin-token"),
        Some(&gateway_request),
    )
    .await;
    assert_eq!(status, 200, "{gateway}");
    assert_eq!(gateway["id"], "ctp-a-td");
    assert_eq!(gateway["ownership"], "managed");
    assert_eq!(gateway["host"], "remote-1");
    assert_eq!(gateway["role"], "td");
    let gateway_text = gateway.to_string();
    assert!(!gateway_text.contains("secret-password"));
    assert!(!gateway_text.contains("secret-auth"));
    assert!(gateway["endpoint"]["socket"].as_str().is_some());

    // Node registry must not persist CTP credentials; the agent's private
    // state/config does, with restrictive permissions.
    let node_registry = std::fs::read_to_string(root.join("registry.json")).expect("registry");
    assert!(node_registry.contains("ctp-a-td"));
    assert!(!node_registry.contains("secret-password"));
    assert!(!node_registry.contains("secret-auth"));
    let agent_state_text = std::fs::read_to_string(agent_state.join("state.json")).expect("state");
    assert!(agent_state_text.contains("secret-password"));
    {
        use std::os::unix::fs::PermissionsExt;
        let mode = std::fs::metadata(agent_state.join("state.json"))
            .expect("meta")
            .permissions()
            .mode()
            & 0o777;
        assert_eq!(mode, 0o600);
        let mode = std::fs::metadata(agent_state.join("gateways/ctp-a-td.toml"))
            .expect("meta")
            .permissions()
            .mode()
            & 0o777;
        assert_eq!(mode, 0o600);
    }

    let account_request = json!({
        "id": "ctp-a",
        "td_gateway": "ctp-a-td",
        "label": "Managed CTP",
    });
    let (status, account) = http(
        admin_addr,
        "POST",
        "/admin/accounts",
        Some("admin-token"),
        Some(&account_request),
    )
    .await;
    assert_eq!(status, 200, "{account}");
    assert_eq!(account["id"], "ctp-a");
    assert_eq!(account["primary"], true);
    assert_eq!(account["active"], true);
    let (status, listed) = http(
        admin_addr,
        "GET",
        "/admin/accounts",
        Some("admin-token"),
        None,
    )
    .await;
    assert_eq!(status, 200, "{listed}");
    assert_eq!(listed["default"], "ctp-a");

    // The fake gateway does not listen, so the account is active/reconnecting
    // but not ready; deletion with force must still succeed and clean up the
    // gateway through the remote agent.
    let (status, deleted) = http(
        admin_addr,
        "DELETE",
        "/admin/accounts/ctp-a?force=true",
        Some("admin-token"),
        None,
    )
    .await;
    assert_eq!(status, 200, "{deleted}");
    let (status, deleted_gateway) = http(
        admin_addr,
        "DELETE",
        "/admin/gateways/ctp-a-td",
        Some("admin-token"),
        None,
    )
    .await;
    assert_eq!(status, 200, "{deleted_gateway}");
    assert!(!agent_state.join("gateways/ctp-a-td.toml").exists());
    let (status, gateways) = http(
        admin_addr,
        "GET",
        "/admin/gateways",
        Some("admin-token"),
        None,
    )
    .await;
    assert_eq!(status, 200);
    assert_eq!(gateways["gateways"].as_array().map(Vec::len), Some(0));

    let (status, hosts) = http(admin_addr, "GET", "/admin/hosts", Some("admin-token"), None).await;
    assert_eq!(status, 200);
    assert_eq!(hosts["hosts"][0]["id"], "remote-1");
    assert_eq!(hosts["hosts"][0]["has_token"], true);
    assert!(!hosts.to_string().contains("agent-token"));

    admin_task.abort();
    let _ = manager.shutdown().await;
    agent_task.abort();
    let _ = agent_runtime.shutdown().await;
}
