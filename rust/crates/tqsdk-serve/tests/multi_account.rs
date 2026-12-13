use std::collections::BTreeMap;

use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tqsdk_serve::{ActorHandle, ServeSettings, serve_listener};

fn settings(account: &str) -> ServeSettings {
    ServeSettings {
        bind: "127.0.0.1".to_string(),
        account_ids: vec!["a".to_string(), "b".to_string()],
        primary_account: account.to_string(),
        default_account: account.to_string(),
        ..ServeSettings::default()
    }
}

async fn get(addr: std::net::SocketAddr, path: &str) -> (u16, String) {
    let mut stream = TcpStream::connect(addr).await.expect("connect");
    let request = format!("GET {path} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
    stream.write_all(request.as_bytes()).await.expect("write");
    let mut response = Vec::new();
    stream.read_to_end(&mut response).await.expect("read");
    let text = String::from_utf8_lossy(&response).to_string();
    let status = text
        .split_whitespace()
        .nth(1)
        .and_then(|value| value.parse().ok())
        .unwrap_or(0);
    (status, text)
}

#[tokio::test]
async fn routes_account_query_to_actor() {
    let (ipc_a, _rx_a) = tqsdk_ipc::channel();
    let (ipc_b, _rx_b) = tqsdk_ipc::channel();
    let actor_a = ActorHandle::spawn(settings("a"), ipc_a);
    let actor_b = ActorHandle::spawn(settings("b"), ipc_b);
    let mut accounts = BTreeMap::new();
    accounts.insert("a".to_string(), actor_a.clone());
    accounts.insert("b".to_string(), actor_b);
    let router = actor_a.with_accounts(accounts);

    let listener = TcpListener::bind("127.0.0.1:0").await.expect("listener");
    let addr = listener.local_addr().expect("addr");
    let task = tokio::spawn(async move { serve_listener(router, listener).await });

    let (status, body) = get(addr, "/accounts?account=b").await;
    assert_eq!(status, 200);
    assert!(body.contains("\"default\":\"b\""), "{body}");

    let (status, body) = get(addr, "/accounts?account=missing").await;
    assert_eq!(status, 404);
    assert!(body.contains("account not found"), "{body}");

    task.abort();
}

async fn get_with_token(addr: std::net::SocketAddr, path: &str, token: &str) -> u16 {
    let mut stream = TcpStream::connect(addr).await.expect("connect");
    let request = format!(
        "GET {path} HTTP/1.1\r\nHost: localhost\r\nX-Tqsdk-Token: {token}\r\nConnection: close\r\n\r\n"
    );
    stream.write_all(request.as_bytes()).await.expect("write");
    let mut response = Vec::new();
    stream.read_to_end(&mut response).await.expect("read");
    String::from_utf8_lossy(&response)
        .split_whitespace()
        .nth(1)
        .and_then(|value| value.parse().ok())
        .unwrap_or(0)
}

#[tokio::test]
async fn token_auth_is_enforced() {
    let (ipc, _rx) = tqsdk_ipc::channel();
    let actor = ActorHandle::spawn(
        ServeSettings {
            auth_token: Some("secret".to_string()),
            ..settings("a")
        },
        ipc,
    );
    let listener = TcpListener::bind("127.0.0.1:0").await.expect("listener");
    let addr = listener.local_addr().expect("addr");
    let task = tokio::spawn(async move { serve_listener(actor, listener).await });

    let (status, _) = get(addr, "/accounts").await;
    assert_eq!(status, 401);
    assert_eq!(get_with_token(addr, "/accounts", "secret").await, 200);
    assert_eq!(get_with_token(addr, "/healthz", "wrong").await, 200);
    task.abort();
}
