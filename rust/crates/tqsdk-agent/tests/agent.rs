#![cfg(unix)]

use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use tokio::io::{AsyncReadExt, AsyncWriteExt};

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
        token_file: None,
        state_dir: state_dir.clone(),
        gateway_bin,
        restart_delay: Duration::from_millis(100),
        log_max_bytes: 1024 * 1024,
        log_keep_files: 2,
        supervision: Default::default(),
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
        token_file: None,
        state_dir: state_dir.clone(),
        gateway_bin,
        restart_delay: Duration::from_millis(50),
        log_max_bytes: 1024 * 1024,
        log_keep_files: 2,
        supervision: Default::default(),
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
    // Allocating a free port and binding the TLS listener are separate steps;
    // retry with a fresh port if another process grabs it in between.
    let mut attempt = 0usize;
    let (runtime, server_task, url, client) = loop {
        attempt += 1;
        let port = {
            let listener = std::net::TcpListener::bind("127.0.0.1:0").expect("free port");
            listener.local_addr().expect("addr").port()
        };
        let state_dir = root.join(format!("agent-state-{attempt}"));
        let config = AgentConfig {
            id: "remote".to_string(),
            token: "remote-secret".to_string(),
            token_file: None,
            state_dir,
            gateway_bin: fake_gateway_script(&root),
            restart_delay: Duration::from_millis(100),
            log_max_bytes: 1024 * 1024,
            log_keep_files: 2,
            supervision: Default::default(),
            transport: AgentTransport::Tcp(format!("127.0.0.1:{port}")),
            tls: Some(server_tls.clone()),
        };
        let runtime = AgentRuntime::start(config).await.expect("runtime");
        let server_runtime = runtime.clone();
        let server_task = tokio::spawn(async move {
            server::serve_agent(server_runtime, std::future::pending::<()>()).await
        });
        let url = format!("https://127.0.0.1:{port}");
        let mut candidate_client = None;
        for _ in 0..40 {
            if server_task.is_finished() {
                break;
            }
            if let Ok(candidate) = AgentClient::new_http(&url, "remote-secret", Some(&client_tls))
                && let Ok(info) = candidate.info().await
            {
                assert_eq!(info.agent_id, "remote");
                candidate_client = Some(candidate);
                break;
            }
            tokio::time::sleep(Duration::from_millis(25)).await;
        }
        if let Some(client) = candidate_client {
            break (runtime, server_task, url, client);
        }
        server_task.abort();
        runtime.shutdown().await;
        if attempt >= 5 {
            panic!("mTLS agent client did not connect after {attempt} attempts");
        }
    };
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

async fn raw_uds_http(socket: &Path, path: &str, token: Option<&str>) -> (u16, String) {
    let mut stream = tokio::net::UnixStream::connect(socket)
        .await
        .expect("connect uds");
    let mut request = format!("GET {path} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n");
    if let Some(token) = token {
        request.push_str(&format!("x-tqsdk-agent-token: {token}\r\n"));
    }
    request.push_str("\r\n");
    stream.write_all(request.as_bytes()).await.expect("write");
    let mut response = Vec::new();
    stream.read_to_end(&mut response).await.expect("read");
    let text = String::from_utf8_lossy(&response).to_string();
    let (head, body) = text.split_once("\r\n\r\n").unwrap_or(("", ""));
    let status = head
        .split_whitespace()
        .nth(1)
        .and_then(|value| value.parse().ok())
        .unwrap_or(0);
    (status, body.to_string())
}

#[tokio::test]
async fn agent_token_file_metrics_and_orphan_cleanup() {
    let root = temp_root("hardening");
    let socket = root.join("agent.sock");
    let state_dir = root.join("agent-state");
    let gateways_dir = state_dir.join("gateways");
    let run_dir = state_dir.join("run");
    std::fs::create_dir_all(&gateways_dir).expect("gateways dir");
    std::fs::create_dir_all(&run_dir).expect("run dir");
    let stale_config = gateways_dir.join("stale-td.toml");
    std::fs::write(&stale_config, "# stale").expect("stale config");
    let mut stale_child = std::process::Command::new("sh")
        .arg("-c")
        .arg("while :; do sleep 1; done")
        .arg("--")
        .arg(&stale_config)
        .spawn()
        .expect("spawn stale process");
    let stale_pid = stale_child.id();
    std::fs::write(run_dir.join("stale-td.pid"), format!("{stale_pid}\n")).expect("pid file");
    std::fs::write(run_dir.join("stale-td.sock"), b"").expect("stale sock");

    let token_file = root.join("agent.token");
    std::fs::write(&token_file, "token-one\n").expect("token file");
    let config_path = root.join("agent.toml");
    std::fs::write(
        &config_path,
        format!(
            r#"
[agent]
id = "local"
socket = "{}"
token_file = "{}"
state_dir = "{}"
gateway_bin = "{}"
restart_delay_ms = 100
log_max_bytes = 4096
log_keep_files = 2
supervision = "process"
"#,
            socket.display(),
            token_file.display(),
            state_dir.display(),
            fake_gateway_script(&root).display()
        ),
    )
    .expect("agent config");
    let config = AgentConfig::load(&config_path).expect("load agent config");
    assert_eq!(config.token, "token-one");
    assert_eq!(config.log_max_bytes, 4096);
    assert_eq!(config.log_keep_files, 2);
    let runtime = AgentRuntime::start(config.clone()).await.expect("runtime");
    let mut terminated = false;
    for _ in 0..100 {
        if stale_child.try_wait().expect("wait stale").is_some() {
            terminated = true;
            break;
        }
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
    if !terminated {
        // Reap/kill on failure so a failed assertion does not leak a child.
        let _ = stale_child.kill();
        let _ = stale_child.wait();
    }
    assert!(terminated, "stale gateway process must be terminated");
    assert!(!run_dir.join("stale-td.pid").exists());
    assert!(!run_dir.join("stale-td.sock").exists());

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
    let client = AgentClient::new_uds(socket.clone(), "token-one");
    client
        .put_gateway(&ctp_spec("ctp-metrics"))
        .await
        .expect("put");
    let mut running = None;
    for _ in 0..200 {
        if let Ok(status) = client.gateway("ctp-metrics").await
            && status.state == AgentGatewayState::Running
        {
            running = Some(status);
            break;
        }
        tokio::time::sleep(Duration::from_millis(20)).await;
    }
    assert!(running.is_some(), "gateway must start");

    let (status, body) = raw_uds_http(&socket, "/metrics", Some("token-one")).await;
    assert_eq!(status, 200, "{body}");
    assert!(body.contains("tqsdk_agent_up 1"));
    assert!(body.contains("tqsdk_agent_gateways 1"));
    assert!(body.contains("state=\"running\""));

    std::fs::write(&token_file, "token-two\n").expect("rotate token");
    let (status, _) = raw_uds_http(&socket, "/v1/info", Some("token-one")).await;
    assert_eq!(status, 401);
    let client2 = AgentClient::new_uds(socket.clone(), "token-two");
    client2.info().await.expect("new token works");

    let _ = client2.delete_gateway("ctp-metrics").await;
    let _ = shutdown_tx.send(());
    let _ = server_task.await;
    runtime.shutdown().await;
}
