#![cfg(unix)]

use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use tqsdk_agent::config::{AgentConfig, AgentTransport};
use tqsdk_agent::model::{AgentGatewayState, CtpSpec, GatewayRole, ManagedGatewaySpec};
use tqsdk_agent::{AgentClient, AgentRuntime, server};
use tqsdk_ipc::TlsOptions;

fn temp_root(name: &str) -> PathBuf {
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .expect("clock")
        .as_nanos();
    let root = std::env::temp_dir().join(format!(
        "tqsdk-agent-test-{name}-{}-{stamp}",
        std::process::id()
    ));
    std::fs::create_dir_all(&root).expect("temp dir");
    root
}

fn fake_gateway_script(root: &Path) -> PathBuf {
    let path = root.join("fake-gw.sh");
    std::fs::write(
        &path,
        "#!/bin/sh\ntrap 'exit 0' TERM INT\nwhile :; do sleep 0.2; done\n",
    )
    .expect("write script");
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(&path, std::fs::Permissions::from_mode(0o755))
            .expect("chmod script");
    }
    path
}

fn ctp_spec(id: &str) -> ManagedGatewaySpec {
    ManagedGatewaySpec {
        id: id.to_string(),
        role: GatewayRole::Td,
        md_kind: None,
        td_kind: Some("ctp".to_string()),
        tq_md: None,
        mock_md: None,
        ctp: Some(CtpSpec {
            md_front: "tcp://md.example:1".to_string(),
            td_front: "tcp://td.example:2".to_string(),
            broker_id: "9999".to_string(),
            user_id: "259377".to_string(),
            password: "very-secret-password".to_string(),
            auth_code: "very-secret-auth".to_string(),
            app_id: "app".to_string(),
            ..Default::default()
        }),
        sim_td: None,
        tq_td: None,
        controller_id: Some("node-test".to_string()),
        ipc: None,
    }
}

fn mode_of(path: &Path) -> u32 {
    use std::os::unix::fs::PermissionsExt;
    std::fs::metadata(path)
        .expect("metadata")
        .permissions()
        .mode()
        & 0o777
}

async fn wait_running(client: &AgentClient, id: &str) -> tqsdk_agent::AgentGatewayStatus {
    for _ in 0..200 {
        if let Ok(status) = client.gateway(id).await
            && status.state == AgentGatewayState::Running
            && status.pid.is_some()
        {
            return status;
        }
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
    panic!("gateway {id} did not become running");
}

fn pid_alive(pid: u32) -> bool {
    Path::new(&format!("/proc/{pid}")).exists()
}

#[tokio::test]
async fn agent_supervises_gateway_persists_state_and_redacts_secrets() {
    let root = temp_root("uds");
    let socket = root.join("agent.sock");
    let state_dir = root.join("agent-state");
    let gateway_bin = fake_gateway_script(&root);
    let config = AgentConfig {
        id: "local".to_string(),
        token: "agent-secret".to_string(),
        state_dir: state_dir.clone(),
        gateway_bin,
        restart_delay: Duration::from_millis(100),
        transport: AgentTransport::Uds(socket.clone()),
        tls: None,
    };
    let runtime = AgentRuntime::start(config.clone()).await.expect("runtime");
    let (shutdown_tx, shutdown_rx) = tokio::sync::oneshot::channel::<()>();
    let server_runtime = runtime.clone();
    let server_task = tokio::spawn(async move {
        server::serve_agent(server_runtime, async move {
            let _ = shutdown_rx.await;
        })
        .await
    });
    for _ in 0..200 {
        if socket.exists() {
            break;
        }
        tokio::time::sleep(Duration::from_millis(20)).await;
    }

    let client = AgentClient::new_uds(socket.clone(), "agent-secret");
    let wrong = AgentClient::new_uds(socket.clone(), "wrong-token");
    assert!(wrong.info().await.is_err(), "wrong token must be rejected");
    let info = client.info().await.expect("agent info");
    assert_eq!(info.agent_id, "local");
    assert_eq!(info.api_version, 1);

    let status = client
        .put_gateway(&ctp_spec("ctp-a-td"))
        .await
        .expect("put gateway");
    let status_json = serde_json::to_string(&status).expect("status json");
    assert!(!status_json.contains("very-secret"));
    let running = wait_running(&client, "ctp-a-td").await;
    assert_eq!(
        running.endpoint.as_ref().map(|e| e.transport.as_str()),
        Some("uds")
    );
    assert_eq!(mode_of(&state_dir), 0o700);
    assert_eq!(mode_of(&state_dir.join("gateways/ctp-a-td.toml")), 0o600);
    assert_eq!(mode_of(&state_dir.join("state.json")), 0o600);
    assert_eq!(mode_of(&state_dir.join("logs/ctp-a-td.log")), 0o600);
    let config_text =
        std::fs::read_to_string(state_dir.join("gateways/ctp-a-td.toml")).expect("config");
    assert!(config_text.contains("very-secret-password"));
    assert!(config_text.contains("kind = \"ctp\""));
    assert!(config_text.contains("kind = \"none\""));
    let list = client.list_gateways().await.expect("list");
    assert_eq!(list.len(), 1);
    assert!(
        !serde_json::to_string(&list)
            .expect("list json")
            .contains("very-secret")
    );

    // Restart replaces the process generation.
    let restarted = client.restart_gateway("ctp-a-td").await.expect("restart");
    assert!(restarted.config_version > running.config_version);
    let _ = wait_running(&client, "ctp-a-td").await;

    // Shutdown stops children but preserves desired state.
    let old_pid = client
        .gateway("ctp-a-td")
        .await
        .expect("status")
        .pid
        .expect("pid");
    server_task.abort();
    let _ = server_task.await;
    runtime.shutdown().await;
    for _ in 0..100 {
        if !pid_alive(old_pid) {
            break;
        }
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
    assert!(!pid_alive(old_pid), "gateway child must be stopped");

    // A fresh runtime recovers persisted gateways from state.json.
    let runtime2 = AgentRuntime::start(config.clone()).await.expect("runtime2");
    let _ = std::fs::remove_file(&socket);
    let server_runtime2 = runtime2.clone();
    let (shutdown2_tx, shutdown2_rx) = tokio::sync::oneshot::channel::<()>();
    let server_task2 = tokio::spawn(async move {
        server::serve_agent(server_runtime2, async move {
            let _ = shutdown2_rx.await;
        })
        .await
    });
    for _ in 0..200 {
        if socket.exists() {
            break;
        }
        tokio::time::sleep(Duration::from_millis(20)).await;
    }
    let recovered = wait_running(&client, "ctp-a-td").await;
    assert!(recovered.pid.is_some());
    let deleted = client.delete_gateway("ctp-a-td").await.expect("delete");
    assert!(deleted.ok);
    assert!(!state_dir.join("gateways/ctp-a-td.toml").exists());
    runtime2.shutdown().await;
    let _ = shutdown2_tx.send(());
    let _ = server_task2.await;
    let _ = shutdown_tx;
}

#[tokio::test]
async fn agent_delete_removes_config_and_stops_process() {
    let root = temp_root("delete");
    let socket = root.join("agent.sock");
    let state_dir = root.join("agent-state");
    let gateway_bin = fake_gateway_script(&root);
    let config = AgentConfig {
        id: "local".to_string(),
        token: "token".to_string(),
        state_dir: state_dir.clone(),
        gateway_bin,
        restart_delay: Duration::from_millis(50),
        transport: AgentTransport::Uds(socket.clone()),
        tls: None,
    };
    let runtime = AgentRuntime::start(config).await.expect("runtime");
    let server_runtime = runtime.clone();
    let server_task = tokio::spawn(async move {
        server::serve_agent(server_runtime, std::future::pending::<()>()).await
    });
    for _ in 0..200 {
        if socket.exists() {
            break;
        }
        tokio::time::sleep(Duration::from_millis(20)).await;
    }
    let client = AgentClient::new_uds(socket, "token");
    client.put_gateway(&ctp_spec("ctp-del")).await.expect("put");
    let running = wait_running(&client, "ctp-del").await;
    let pid = running.pid.expect("pid");
    let deleted = client.delete_gateway("ctp-del").await.expect("delete");
    assert!(deleted.ok);
    assert!(!state_dir.join("gateways/ctp-del.toml").exists());
    assert!(client.gateway("ctp-del").await.is_err());
    for _ in 0..100 {
        if !pid_alive(pid) {
            break;
        }
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
    assert!(!pid_alive(pid), "deleted gateway process must stop");
    assert!(client.list_gateways().await.expect("list").is_empty());
    server_task.abort();
    runtime.shutdown().await;
}

#[tokio::test]
async fn remote_agent_requires_mutual_tls_and_token() {
    let root = temp_root("mtls");
    let fixture = Path::new(env!("CARGO_MANIFEST_DIR")).join("../tqsdk-ipc/tests/fixtures/tls");
    let port = {
        let listener = std::net::TcpListener::bind("127.0.0.1:0").expect("free port");
        listener.local_addr().expect("addr").port()
    };
    let server_tls = TlsOptions {
        ca_file: fixture.join("ca.pem"),
        cert_file: fixture.join("server.pem"),
        key_file: fixture.join("server.key"),
        server_name: "localhost".to_string(),
        verify_peer: true,
        require_client_cert: true,
    };
    let client_tls = TlsOptions {
        ca_file: fixture.join("ca.pem"),
        cert_file: fixture.join("client.pem"),
        key_file: fixture.join("client.key"),
        server_name: "localhost".to_string(),
        verify_peer: true,
        require_client_cert: false,
    };
    let rogue_tls = TlsOptions {
        ca_file: fixture.join("ca.pem"),
        cert_file: fixture.join("rogue_client.pem"),
        key_file: fixture.join("rogue_client.key"),
        server_name: "localhost".to_string(),
        verify_peer: true,
        require_client_cert: false,
    };
    let state_dir = root.join("agent-state");
    let config = AgentConfig {
        id: "remote".to_string(),
        token: "remote-secret".to_string(),
        state_dir,
        gateway_bin: fake_gateway_script(&root),
        restart_delay: Duration::from_millis(100),
        transport: AgentTransport::Tcp(format!("127.0.0.1:{port}")),
        tls: Some(server_tls),
    };
    let runtime = AgentRuntime::start(config).await.expect("runtime");
    let server_runtime = runtime.clone();
    let server_task = tokio::spawn(async move {
        server::serve_agent(server_runtime, std::future::pending::<()>()).await
    });
    let url = format!("https://localhost:{port}");
    let mut client = None;
    for _ in 0..100 {
        match AgentClient::new_http(&url, "remote-secret", Some(&client_tls)) {
            Ok(candidate) => {
                if let Ok(info) = candidate.info().await {
                    assert_eq!(info.agent_id, "remote");
                    client = Some(candidate);
                    break;
                }
            }
            Err(error) => panic!("client ctor: {error}"),
        }
        tokio::time::sleep(Duration::from_millis(50)).await;
    }
    let client = client.expect("mTLS agent client connected");
    let wrong_token = AgentClient::new_http(&url, "wrong", Some(&client_tls)).expect("client");
    assert!(wrong_token.info().await.is_err());
    let rogue = AgentClient::new_http(&url, "remote-secret", Some(&rogue_tls)).expect("client");
    assert!(
        rogue.info().await.is_err(),
        "untrusted client cert must fail"
    );
    let no_identity = AgentClient::new_http(
        &url,
        "remote-secret",
        Some(&TlsOptions {
            ca_file: fixture.join("ca.pem"),
            cert_file: PathBuf::new(),
            key_file: PathBuf::new(),
            server_name: "localhost".to_string(),
            verify_peer: true,
            require_client_cert: false,
        }),
    )
    .expect("client");
    assert!(
        no_identity.info().await.is_err(),
        "client certificate is required"
    );
    let _ = client.list_gateways().await.expect("list over mTLS");
    server_task.abort();
    runtime.shutdown().await;
}

#[test]
fn agent_config_rejects_insecure_non_loopback_bind() {
    let root = temp_root("config");
    let path = root.join("agent.toml");
    std::fs::write(
        &path,
        format!(
            r#"
[agent]
id = "remote"
bind = "0.0.0.0:18443"
token = "token"
state_dir = "{}"
gateway_bin = "/bin/true"
"#,
            root.join("state").display()
        ),
    )
    .expect("config");
    let error = AgentConfig::load(&path).expect_err("must reject insecure bind");
    assert!(error.to_string().contains("tls") || error.to_string().contains("TLS"));

    std::fs::write(
        &path,
        format!(
            r#"
[agent]
id = "remote"
bind = "127.0.0.1:18443"
state_dir = "{}"
gateway_bin = "/bin/true"
"#,
            root.join("state").display()
        ),
    )
    .expect("config");
    assert!(AgentConfig::load(&path).is_err(), "tcp requires token");
}
