#![cfg(unix)]

use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use tqsdk_catalog::Catalog;
use tqsdk_ipc::TlsOptions;
use tqsdk_node::config;
use tqsdk_node::manager::NodeManager;

fn temp_root(name: &str) -> PathBuf {
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .expect("clock")
        .as_nanos();
    let root =
        std::env::temp_dir().join(format!("tqsdk-admin-{name}-{}-{stamp}", std::process::id()));
    std::fs::create_dir_all(&root).expect("temp");
    root
}

fn free_port() -> u16 {
    let listener = std::net::TcpListener::bind("127.0.0.1:0").expect("bind");
    listener.local_addr().expect("addr").port()
}

fn fixture(name: &str) -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../tqsdk-ipc/tests/fixtures/tls")
        .join(name)
}

fn write_node_config(root: &Path, port: u16, admin_extra: &str, tls_extra: &str) -> PathBuf {
    let path = root.join("node.toml");
    std::fs::write(
        &path,
        format!(
            r#"
primary_account = "default"
[manager]
enabled = true
registry_file = "{}"
controller_id = "node-admin-test"
[serve]
bind = "127.0.0.1"
port = 0
[admin]
enabled = true
bind = "127.0.0.1"
port = {port}
{admin_extra}
{tls_extra}
"#,
            root.join("registry.json").display()
        ),
    )
    .expect("write config");
    path
}

async fn wait_port(port: u16) {
    for _ in 0..200 {
        if tokio::net::TcpStream::connect(("127.0.0.1", port))
            .await
            .is_ok()
        {
            return;
        }
        tokio::time::sleep(Duration::from_millis(20)).await;
    }
    panic!("admin port {port} did not open");
}

fn status_of(result: Result<ureq::Response, ureq::Error>) -> u16 {
    match result {
        Ok(response) => response.status(),
        Err(ureq::Error::Status(code, _)) => code,
        Err(error) => panic!("request failed: {error}"),
    }
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn admin_token_file_rotates_audit_and_metrics_work() {
    let root = temp_root("token");
    let port = free_port();
    let token_file = root.join("admin.token");
    let audit_log = root.join("audit.jsonl");
    std::fs::write(&token_file, "token-one\n").expect("token");
    let path = write_node_config(
        &root,
        port,
        &format!(
            "token_file = \"{}\"\naudit_log = \"{}\"\n",
            token_file.display(),
            audit_log.display()
        ),
        "",
    );
    let loaded = config::load(&path).expect("config");
    assert!(loaded.admin.token_file.is_some());
    assert_eq!(loaded.admin.token, "token-one");
    let admin_config = loaded.admin.clone();
    let manager = NodeManager::start(loaded).await.expect("manager");
    let catalog = Catalog::new(Default::default());
    let manager_task = manager.clone();
    let admin_task = tokio::spawn(async move {
        tqsdk_node::admin::serve_admin(
            manager_task,
            catalog,
            &admin_config,
            std::future::pending::<()>(),
        )
        .await
    });
    wait_port(port).await;
    let agent = ureq::AgentBuilder::new()
        .timeout_connect(Duration::from_secs(2))
        .timeout_read(Duration::from_secs(5))
        .build();
    let base = format!("http://127.0.0.1:{port}");

    assert_eq!(
        status_of(agent.get(&format!("{base}/admin/status")).call()),
        401
    );
    let response = agent
        .get(&format!("{base}/admin/status"))
        .set("x-tqsdk-admin-token", "token-one")
        .call()
        .expect("authorized");
    let body: serde_json::Value =
        serde_json::from_str(&response.into_string().expect("body")).expect("json");
    assert_eq!(body["ok"], true);

    std::fs::write(&token_file, "token-two\n").expect("rotate token");
    assert_eq!(
        status_of(
            agent
                .get(&format!("{base}/admin/status"))
                .set("x-tqsdk-admin-token", "token-one")
                .call()
        ),
        401,
        "old token must stop working immediately"
    );
    let response = agent
        .get(&format!("{base}/admin/status"))
        .set("authorization", "Bearer token-two")
        .call()
        .expect("new token");
    assert_eq!(response.status(), 200);

    let response = agent
        .get(&format!("{base}/admin/audit?limit=20"))
        .set("x-tqsdk-admin-token", "token-two")
        .call()
        .expect("audit");
    let body: serde_json::Value =
        serde_json::from_str(&response.into_string().expect("audit body")).expect("json");
    let entries = body["entries"].as_array().expect("entries");
    assert!(entries.len() >= 4, "audit entries: {entries:?}");
    assert!(
        entries
            .iter()
            .any(|entry| entry["auth"] == false && entry["status"] == 401)
    );
    assert!(
        entries
            .iter()
            .any(|entry| entry["auth"] == true && entry["status"] == 200)
    );

    let response = agent
        .get(&format!("{base}/admin/metrics"))
        .set("x-tqsdk-admin-token", "token-two")
        .call()
        .expect("metrics");
    let text = response.into_string().expect("metrics text");
    assert!(text.contains("tqsdk_node_up 1"));
    assert!(text.contains("tqsdk_node_accounts 0"));
    assert!(text.contains("tqsdk_node_gateways 0"));

    let audit_text = std::fs::read_to_string(&audit_log).expect("audit file");
    assert!(audit_text.lines().count() >= 4);
    use std::os::unix::fs::PermissionsExt;
    assert_eq!(
        std::fs::metadata(&audit_log)
            .expect("meta")
            .permissions()
            .mode()
            & 0o077,
        0
    );

    admin_task.abort();
    let _ = manager.shutdown().await;
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn admin_tls_requires_client_certificate_and_supports_https() {
    let root = temp_root("tls");
    let port = free_port();
    let tls_extra = format!(
        r#"
[admin.tls]
ca_file = "{}"
cert_file = "{}"
key_file = "{}"
server_name = "localhost"
verify_peer = true
require_client_cert = true
"#,
        fixture("ca.pem").display(),
        fixture("server.pem").display(),
        fixture("server.key").display()
    );
    let path = write_node_config(&root, port, "token = \"admin-secret\"\n", &tls_extra);
    let loaded = config::load(&path).expect("config");
    assert!(loaded.admin.tls.is_some());
    let admin_config = loaded.admin.clone();
    let manager = NodeManager::start(loaded).await.expect("manager");
    let catalog = Catalog::new(Default::default());
    let manager_task = manager.clone();
    let admin_task = tokio::spawn(async move {
        tqsdk_node::admin::serve_admin(
            manager_task,
            catalog,
            &admin_config,
            std::future::pending::<()>(),
        )
        .await
    });
    wait_port(port).await;

    let client_config = |with_cert: bool| {
        let options = TlsOptions {
            ca_file: fixture("ca.pem"),
            cert_file: if with_cert {
                fixture("client.pem")
            } else {
                PathBuf::new()
            },
            key_file: if with_cert {
                fixture("client.key")
            } else {
                PathBuf::new()
            },
            server_name: "localhost".to_string(),
            verify_peer: true,
            require_client_cert: false,
        };
        ureq::AgentBuilder::new()
            .tls_config(Arc::new(options.client_config().expect("client config")))
            .timeout_connect(Duration::from_secs(2))
            .timeout_read(Duration::from_secs(5))
            .build()
    };
    let base = format!("https://localhost:{port}");
    let no_cert = client_config(false);
    assert!(
        no_cert.get(&format!("{base}/admin/status")).call().is_err(),
        "HTTPS admin with require_client_cert must reject client without cert"
    );
    let with_cert = client_config(true);
    let response = with_cert
        .get(&format!("{base}/admin/status"))
        .set("x-tqsdk-admin-token", "admin-secret")
        .call()
        .expect("authorized mTLS admin request");
    assert_eq!(response.status(), 200);
    let health = with_cert
        .get(&format!("{base}/healthz"))
        .call()
        .expect("healthz over HTTPS without auth");
    assert_eq!(health.status(), 200);

    admin_task.abort();
    let _ = manager.shutdown().await;
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn admin_cors_preflight_allows_configured_origins_only() {
    let root = temp_root("cors");
    let port = free_port();
    let path = write_node_config(
        &root,
        port,
        "token = \"admin-secret\"\nallowed_origins = [\"http://127.0.0.1:5173\"]\n",
        "",
    );
    let loaded = config::load(&path).expect("config");
    assert_eq!(
        loaded.admin.allowed_origins,
        vec!["http://127.0.0.1:5173".to_string()]
    );
    let admin_config = loaded.admin.clone();
    let manager = NodeManager::start(loaded).await.expect("manager");
    let catalog = Catalog::new(Default::default());
    let manager_task = manager.clone();
    let admin_task = tokio::spawn(async move {
        tqsdk_node::admin::serve_admin(
            manager_task,
            catalog,
            &admin_config,
            std::future::pending::<()>(),
        )
        .await
    });
    wait_port(port).await;
    let agent = ureq::AgentBuilder::new()
        .timeout_connect(Duration::from_secs(2))
        .timeout_read(Duration::from_secs(5))
        .build();
    let base = format!("http://127.0.0.1:{port}");

    let preflight = agent
        .request("OPTIONS", &format!("{base}/admin/status"))
        .set("Origin", "http://127.0.0.1:5173")
        .set("Access-Control-Request-Method", "POST")
        .set("Access-Control-Request-Headers", "x-tqsdk-admin-token")
        .call()
        .expect("allowed preflight");
    assert_eq!(preflight.status(), 204);
    assert_eq!(
        preflight.header("access-control-allow-origin"),
        Some("http://127.0.0.1:5173")
    );
    assert!(
        preflight
            .header("access-control-allow-methods")
            .unwrap_or("")
            .contains("POST")
    );
    assert!(
        preflight
            .header("access-control-allow-headers")
            .unwrap_or("")
            .contains("x-tqsdk-admin-token")
    );

    let denied = agent
        .request("OPTIONS", &format!("{base}/admin/status"))
        .set("Origin", "http://evil.example")
        .set("Access-Control-Request-Method", "GET")
        .call();
    assert_eq!(status_of(denied), 403);

    let response = agent
        .get(&format!("{base}/admin/status"))
        .set("Origin", "http://127.0.0.1:5173")
        .set("x-tqsdk-admin-token", "admin-secret")
        .call()
        .expect("authorized CORS GET");
    assert_eq!(response.status(), 200);
    assert_eq!(
        response.header("access-control-allow-origin"),
        Some("http://127.0.0.1:5173")
    );
    assert_eq!(response.header("vary"), Some("Origin"));

    admin_task.abort();
    let _ = manager.shutdown().await;
}
