use futures_util::{SinkExt, StreamExt};
use serde_json::{Value, json};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tokio_tungstenite::{MaybeTlsStream, WebSocketStream, connect_async, tungstenite::Message};
use tqsdk_domain::{MarketDataPatch, TradePatch};
use tqsdk_serve::{ActorHandle, ServeSettings, StatusUpdate, serve_listener};

fn settings(port: u16) -> ServeSettings {
    ServeSettings {
        bind: "127.0.0.1".to_string(),
        port,
        ws_path: "/stream".to_string(),
        heartbeat_interval_ms: 30_000,
        max_clients: 8,
        max_queue: 64,
        slow_consumer_close_after: 16,
        max_queue_bytes: 16_777_216,
        default_account: "default".to_string(),
        primary_account: "default".to_string(),
        node_name: "test".to_string(),
        symbols: Vec::new(),
        ws_binary: false,
        auth_token: None,
        account_ids: vec!["default".to_string()],
        archive_url: "http://127.0.0.1:18093".to_string(),
        archive_token: None,
        archive_tls: None,
        transfer_store: None,
    }
}

async fn spawn() -> (ActorHandle, std::net::SocketAddr) {
    spawn_with(settings(0)).await
}

async fn spawn_with(settings: ServeSettings) -> (ActorHandle, std::net::SocketAddr) {
    let (ipc, mut ipc_rx) = tqsdk_ipc::channel();
    tokio::spawn(async move {
        while let Some(item) = ipc_rx.recv().await {
            match item {
                tqsdk_ipc::IpcOutbound::Command { body, reply } => {
                    let _ = reply.send(Ok(tqsdk_ipc::CommandAckBody {
                        success: true,
                        order_id: body.rid().to_string(),
                        error_msg: String::new(),
                    }));
                }
                tqsdk_ipc::IpcOutbound::Service { reply, .. } => {
                    let _ = reply.send(Ok(tqsdk_ipc::ServiceResponse {
                        rid: 0,
                        ok: false,
                        result: serde_json::json!({}),
                        error: "not implemented in test".to_string(),
                    }));
                }
                tqsdk_ipc::IpcOutbound::Subscribe(_) => {}
            }
        }
    });
    let actor = ActorHandle::spawn(settings, ipc);
    let listener = TcpListener::bind("127.0.0.1:0").await.expect("bind");
    let addr = listener.local_addr().expect("addr");
    tokio::spawn(serve_listener(actor.clone(), listener));
    (actor, addr)
}

async fn http_get(addr: std::net::SocketAddr, path: &str) -> (u16, Value) {
    let mut stream = TcpStream::connect(addr).await.expect("connect");
    let request = format!("GET {path} HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
    stream.write_all(request.as_bytes()).await.expect("write");
    let mut response = Vec::new();
    stream.read_to_end(&mut response).await.expect("read");
    let text = String::from_utf8_lossy(&response);
    let (head, body) = text.split_once("\r\n\r\n").expect("http response");
    let status = head
        .lines()
        .next()
        .and_then(|line| line.split_whitespace().nth(1))
        .and_then(|value| value.parse::<u16>().ok())
        .expect("status");
    let body = serde_json::from_str(body).expect("json body");
    (status, body)
}

async fn http_delete(addr: std::net::SocketAddr, path: &str) -> (u16, Value) {
    let mut stream = TcpStream::connect(addr).await.expect("connect");
    let request = format!("DELETE {path} HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
    stream.write_all(request.as_bytes()).await.expect("write");
    let mut response = Vec::new();
    stream.read_to_end(&mut response).await.expect("read");
    let text = String::from_utf8_lossy(&response);
    let (head, body) = text.split_once("\r\n\r\n").expect("http response");
    let status = head
        .lines()
        .next()
        .and_then(|line| line.split_whitespace().nth(1))
        .and_then(|value| value.parse::<u16>().ok())
        .expect("status");
    (status, serde_json::from_str(body).expect("json body"))
}

async fn http_post(addr: std::net::SocketAddr, path: &str, body: &str) -> (u16, Value) {
    let mut stream = TcpStream::connect(addr).await.expect("connect");
    let request = format!(
        "POST {path} HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
        body.len()
    );
    stream.write_all(request.as_bytes()).await.expect("write");
    let mut response = Vec::new();
    stream.read_to_end(&mut response).await.expect("read");
    let text = String::from_utf8_lossy(&response);
    let (head, body) = text.split_once("\r\n\r\n").expect("http response");
    let status = head
        .lines()
        .next()
        .and_then(|line| line.split_whitespace().nth(1))
        .and_then(|value| value.parse::<u16>().ok())
        .expect("status");
    (status, serde_json::from_str(body).expect("json body"))
}

async fn mark_ready(actor: &ActorHandle) {
    actor
        .apply_trade(
            TradePatch::from_value(&json!({
                "trade": {
                    "": {
                        "user": {
                            "accounts": {"CNY": {"currency": "CNY", "balance": 1000000.0, "available": 1000000.0}},
                            "orders": {},
                            "trades": {},
                            "positions": {}
                        }
                    }
                }
            })),
            true,
        )
        .await
        .expect("trade");
    actor
        .status(StatusUpdate::TradeFrame {
            seq: 1,
            ready: true,
        })
        .await
        .expect("status");
    actor
        .apply_market(MarketDataPatch::from_value(&json!({
            "quotes": {"SHFE.rb2701": {"datetime": "2023-11-14 22:13:20.000000", "last_price": 3800.0, "volume": 42}}
        })))
        .await
        .expect("market");
    actor
        .status(StatusUpdate::MarketFrame { seq: 1 })
        .await
        .expect("status");
}

#[tokio::test]
async fn rest_readiness_quote_and_trading_snapshot() {
    let (actor, addr) = spawn().await;
    let (status, body) = http_get(addr, "/healthz").await;
    assert_eq!(status, 200);
    assert_eq!(body["package"], "tqsdk-cpp");
    assert_eq!(body["version"], "0.5.1");

    let (status, body) = http_get(addr, "/readyz").await;
    assert_eq!(status, 503);
    assert_eq!(body["ready"], false);

    mark_ready(&actor).await;
    let (status, body) = http_get(addr, "/readyz").await;
    assert_eq!(status, 200);
    assert_eq!(body["ready"], true);
    assert_eq!(body["md"]["ready"], true);
    assert_eq!(body["td"]["ready"], true);

    let (status, body) = http_get(addr, "/quote/SHFE.rb2701").await;
    assert_eq!(status, 200);
    assert_eq!(body["instrument_id"], "SHFE.rb2701");
    assert_eq!(body["last_price"], 3800.0);
    assert_eq!(body["volume"], 42);

    let (status, body) = http_get(addr, "/trading-snapshot").await;
    assert_eq!(status, 200);
    assert_eq!(body["account"]["balance"], 1000000.0);
    assert!(body["orders"].as_object().expect("orders").is_empty());

    let (status, body) = http_post(
        addr,
        "/order",
        r#"{"instrument_id":"SHFE.rb2701","direction":"BUY","offset":"OPEN","volume":1}"#,
    )
    .await;
    assert_eq!(status, 200);
    assert_eq!(body["success"], true);
    let order_id = body["order_id"].as_str().unwrap_or("");
    assert!(
        !order_id.is_empty()
            && order_id.len() <= 12
            && order_id.bytes().all(|b| b.is_ascii_digit())
    );

    let (status, body) = http_get(addr, "/orders").await;
    assert_eq!(status, 200);
    assert!(
        body["orders"]
            .as_object()
            .is_some_and(|orders| !orders.is_empty())
    );

    let (status, body) = http_get(addr, "/account?account=missing").await;
    assert_eq!(status, 404);
    assert_eq!(body["account"], "missing");
    assert_eq!(body["error"], "account not found");

    let (status, body) = http_get(addr, "/stream").await;
    assert_eq!(status, 426);
    assert_eq!(body["error"], "websocket upgrade required");

    let (status, body) = http_post(
        addr,
        "/pre-insert",
        r#"{"instrument_id":"SHFE.rb2701","direction":"BUY","offset":"OPEN","price_type":"LIMIT","limit_price":3000.0,"volume":1}"#,
    )
    .await;
    assert_eq!(status, 200);
    assert!(body.is_array());
    assert_eq!(body[0]["ok"], true);

    let (status, body) = http_post(
        addr,
        "/order",
        r#"{"instrument_id":"SHFE.rb2701","direction":"SIDEWAYS","volume":1}"#,
    )
    .await;
    assert_eq!(status, 400);
    assert!(
        body["error"]
            .as_str()
            .unwrap_or("")
            .contains("unknown variant")
    );

    let (status, _body) = http_post(
        addr,
        "/risk/rules",
        r#"{"type":"OPEN_COUNT_LIMIT","limit":0,"symbols":["SHFE.rb2701"]}"#,
    )
    .await;
    assert_eq!(status, 200);
    let (status, body) = http_post(
        addr,
        "/order",
        r#"{"instrument_id":"SHFE.rb2701","direction":"BUY","offset":"OPEN","volume":1}"#,
    )
    .await;
    assert_eq!(status, 200);
    assert_eq!(body["success"], false);
    assert!(body["error"].as_str().unwrap_or("").contains("触发风控"));
    let (status, _body) = http_delete(addr, "/risk/rules").await;
    assert_eq!(status, 200);
}

#[tokio::test]
async fn kline_before_is_served_through_archive() {
    let archive_listener = TcpListener::bind("127.0.0.1:0")
        .await
        .expect("archive bind");
    let archive_addr = archive_listener.local_addr().expect("archive addr");
    let archive_task = tokio::spawn(async move {
        let (mut stream, _) = archive_listener.accept().await.expect("archive accept");
        let mut request = vec![0u8; 4096];
        let read = stream.read(&mut request).await.expect("archive request");
        let request = String::from_utf8_lossy(&request[..read]);
        assert!(
            request.starts_with(
                "GET /v1/klines?symbol=KQ.m%40DCE.m&duration_ns=86400000000000&before_ns=1717430400000000000&limit=300 "
            ),
            "{request}"
        );
        let body = r#"{"symbol":"KQ.m@DCE.m","duration_ns":86400000000000,"bars":[{"datetime":1,"close":2.0}],"has_more":false,"source":"archive","limit":300}"#;
        let response = format!(
            "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
            body.len(),
            body
        );
        stream
            .write_all(response.as_bytes())
            .await
            .expect("archive response");
    });

    let (ipc, mut ipc_rx) = tqsdk_ipc::channel();
    tokio::spawn(async move {
        while let Some(item) = ipc_rx.recv().await {
            match item {
                tqsdk_ipc::IpcOutbound::Command { body, reply } => {
                    let _ = reply.send(Ok(tqsdk_ipc::CommandAckBody {
                        success: true,
                        order_id: body.rid().to_string(),
                        error_msg: String::new(),
                    }));
                }
                tqsdk_ipc::IpcOutbound::Service { reply, .. } => {
                    let _ = reply.send(Ok(tqsdk_ipc::ServiceResponse {
                        rid: 0,
                        ok: false,
                        result: json!({}),
                        error: "not implemented in test".to_string(),
                    }));
                }
                tqsdk_ipc::IpcOutbound::Subscribe(_) => {}
            }
        }
    });
    let actor = ActorHandle::spawn(
        ServeSettings {
            archive_url: format!("http://{archive_addr}"),
            ..settings(0)
        },
        ipc,
    );
    let listener = TcpListener::bind("127.0.0.1:0").await.expect("bind");
    let addr = listener.local_addr().expect("addr");
    tokio::spawn(serve_listener(actor.clone(), listener));

    let (status, body) = http_get(
        addr,
        "/kline/KQ.m%40DCE.m/86400000000000?before=1717430400000000000&limit=300",
    )
    .await;
    assert_eq!(status, 200);
    assert_eq!(body["source"], "archive");
    assert_eq!(body["bars"][0]["close"], 2.0);

    let (status, _) = http_get(
        addr,
        "/kline/KQ.m%40DCE.m/86400000000000?before=not-a-number",
    )
    .await;
    assert_eq!(status, 400);

    archive_task.await.expect("archive task");
}

async fn next_ws_json(ws: &mut WebSocketStream<MaybeTlsStream<TcpStream>>) -> Value {
    loop {
        let message = tokio::time::timeout(std::time::Duration::from_secs(3), ws.next())
            .await
            .expect("ws timeout")
            .expect("ws closed")
            .expect("ws error");
        match message {
            Message::Text(text) => return serde_json::from_str(text.as_str()).expect("json"),
            Message::Binary(bytes) => return tqsdk_ipc::msgpack::decode(&bytes).expect("msgpack"),
            Message::Ping(_) | Message::Pong(_) => continue,
            Message::Close(_) => panic!("unexpected close"),
            Message::Frame(_) => continue,
        }
    }
}

#[tokio::test]
async fn websocket_subscribe_snapshot_and_diff() {
    let (actor, addr) = spawn().await;
    let url = format!("ws://127.0.0.1:{}/stream", addr.port());
    let (mut ws, _) = connect_async(url).await.expect("ws connect");

    let welcome = next_ws_json(&mut ws).await;
    assert_eq!(welcome["type"], "welcome");
    assert_eq!(welcome["encoding"], "json");

    ws.send(Message::Text(
        json!({"op": "subscribe", "symbols": ["SHFE.rb2701"], "topics": []})
            .to_string()
            .into(),
    ))
    .await
    .expect("subscribe");
    let subscribed = next_ws_json(&mut ws).await;
    assert_eq!(subscribed["type"], "subscribed");
    let snapshot = next_ws_json(&mut ws).await;
    assert_eq!(snapshot["type"], "snapshot");
    assert!(snapshot["data"]["quotes"]["SHFE.rb2701"]["last_price"].is_null());

    actor
        .apply_market(MarketDataPatch::from_value(&json!({
            "quotes": {"SHFE.rb2701": {"datetime": "2023-11-14 22:13:20.000000", "last_price": 3800.0, "volume": 42}}
        })))
        .await
        .expect("market");
    actor
        .status(StatusUpdate::MarketFrame { seq: 1 })
        .await
        .expect("status");

    let diff = next_ws_json(&mut ws).await;
    assert_eq!(diff["type"], "diff");
    assert_eq!(diff["seq"], 1);
    let quote = &diff["data"]["quotes"]["SHFE.rb2701"];
    assert_eq!(quote["last_price"], 3800.0);
    assert_eq!(quote["volume"], 42);
    assert!(quote.get("open").is_none());

    ws.send(Message::Text(json!({"op": "ping"}).to_string().into()))
        .await
        .expect("ping");
    let pong = next_ws_json(&mut ws).await;
    assert_eq!(pong["type"], "pong");
    let _ = ws.close(None).await;
}

#[tokio::test]
async fn websocket_msgpack_negotiation() {
    let (_actor, addr) = spawn().await;
    let url = format!("ws://127.0.0.1:{}/stream?encoding=msgpack", addr.port());
    let (mut ws, _) = connect_async(url).await.expect("ws connect");
    match ws.next().await.expect("welcome").expect("welcome ok") {
        Message::Binary(bytes) => {
            let welcome = tqsdk_ipc::msgpack::decode(&bytes).expect("welcome msgpack");
            assert_eq!(welcome["type"], "welcome");
            assert_eq!(welcome["encoding"], "msgpack");
        }
        other => panic!("expected binary welcome, got {other:?}"),
    }
    ws.send(Message::Text(
        json!({"op": "subscribe", "symbols": ["SHFE.rb2701"]})
            .to_string()
            .into(),
    ))
    .await
    .expect("subscribe");
    for expected in ["subscribed", "snapshot"] {
        match ws.next().await.expect("message").expect("message ok") {
            Message::Binary(bytes) => {
                let value = tqsdk_ipc::msgpack::decode(&bytes).expect("msgpack");
                assert_eq!(value["type"], expected);
            }
            other => panic!("expected binary {expected}, got {other:?}"),
        }
    }
    let _ = ws.close(None).await;
}

#[tokio::test]
async fn intentional_unsupported_endpoints_return_explicit_errors() {
    let (_actor, addr) = spawn().await;

    let (status, body) = http_post(addr, "/accounts", "{}").await;
    assert_eq!(status, 501, "{body}");
    assert_eq!(body["error"], "phase 1 node is read-only");

    let (status, body) = http_delete(addr, "/accounts/other").await;
    assert_eq!(status, 501, "{body}");
    assert_eq!(body["error"], "phase 1 node is read-only");

    let (status, body) = http_get(addr, "/catalog/options/products").await;
    assert_eq!(status, 503, "{body}");
    assert_eq!(body["error"], "catalog is not loaded");

    let (status, body) = http_get(addr, "/option/analytics/SHFE.rb2701").await;
    assert_eq!(status, 503, "{body}");
    assert_eq!(body["error"], "catalog is not loaded");

    let (status, body) = http_get(addr, "/option/surface/SHFE.rb2701").await;
    assert_eq!(status, 503, "{body}");
    assert_eq!(body["error"], "catalog is not loaded");

    let (status, body) = http_get(addr, "/kline-cache/status").await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["enabled"], false);

    let (status, body) = http_get(addr, "/tick-cache/status").await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["enabled"], false);
    assert_eq!(body["ready"], false);

    let (status, body) = http_get(addr, "/settlement?trading_day=20261214").await;
    assert_eq!(status, 502, "{body}");
    assert_eq!(body["error"], "not implemented in test");

    let (status, body) = http_get(addr, "/transfer/banks").await;
    assert_eq!(status, 502, "{body}");
    assert_eq!(body["error"], "not implemented in test");

    let (status, body) = http_post(
        addr,
        "/transfer",
        r#"{"direction":"bank_to_future","bank_id":"B","bank_account":"A","bank_password":"p","amount":1.0,"idempotency_key":"k"}"#,
    )
    .await;
    assert_eq!(status, 502, "{body}");
    assert_eq!(body["error"], "not implemented in test");

    let (status, body) = http_post(addr, "/unknown-write", "{}").await;
    assert_eq!(status, 501, "{body}");
    assert_eq!(body["error"], "phase 1 node is read-only");

    let (status, body) = http_get(addr, "/unknown-read").await;
    assert_eq!(status, 404, "{body}");
    assert_eq!(body["error"], "not found");
}

async fn http_get_raw(addr: std::net::SocketAddr, path: &str) -> (u16, String, String) {
    let mut stream = TcpStream::connect(addr).await.expect("connect");
    let request = format!("GET {path} HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
    stream.write_all(request.as_bytes()).await.expect("write");
    let mut response = Vec::new();
    stream.read_to_end(&mut response).await.expect("read");
    let text = String::from_utf8_lossy(&response).into_owned();
    let (head, body) = text.split_once("\r\n\r\n").expect("http response");
    let status = head
        .lines()
        .next()
        .and_then(|line| line.split_whitespace().nth(1))
        .and_then(|value| value.parse::<u16>().ok())
        .expect("status");
    (status, head.to_string(), body.to_string())
}

#[tokio::test]
async fn openapi_and_docs_endpoints_are_served() {
    let (_actor, addr) = spawn().await;

    let (status, head, body) = http_get_raw(addr, "/openapi.json").await;
    assert_eq!(status, 200);
    assert!(
        head.to_ascii_lowercase()
            .contains("content-type: application/json")
    );
    let spec: Value = serde_json::from_str(&body).expect("openapi json");
    assert_eq!(spec["openapi"], "3.1.0");
    assert_eq!(spec["info"]["title"], "TQSDK Backend API");
    assert_eq!(
        spec["paths"]["/order"]["post"]["operationId"],
        "node_insert_order_post"
    );
    assert_eq!(
        spec["paths"]["/admin/status"]["get"]["operationId"],
        "admin_status"
    );
    assert!(spec["paths"]["/v1/klines"]["get"].is_object());
    assert!(spec["paths"]["/stream"]["get"]["responses"]["101"].is_object());
    assert!(spec["x-tqsdk-websocket"]["client_messages"].is_array());
    assert!(
        spec["x-tqsdk-ipc"]["frame_types"].is_object()
            || spec["x-tqsdk-ipc"]["frame_types"].is_array()
    );

    let (status, head, body) = http_get_raw(addr, "/openapi.yaml").await;
    assert_eq!(status, 200);
    assert!(
        head.to_ascii_lowercase()
            .contains("content-type: application/yaml")
    );
    assert!(body.starts_with("openapi: 3.1.0"));

    let (status, head, body) = http_get_raw(addr, "/docs").await;
    assert_eq!(status, 200);
    assert!(
        head.to_ascii_lowercase()
            .contains("content-type: text/html")
    );
    assert!(body.contains("SwaggerUIBundle"));
    assert!(body.contains("/openapi.json"));
    assert!(body.contains("docs/assets/swagger-ui-bundle.js"));
    assert!(!body.contains("unpkg.com"));

    let (status, head, body) = http_get_raw(addr, "/docs/assets/swagger-ui.css").await;
    assert_eq!(status, 200);
    assert!(head.to_ascii_lowercase().contains("content-type: text/css"));
    assert!(body.contains(".swagger-ui"));

    let (status, head, body) = http_get_raw(addr, "/docs/assets/swagger-ui-bundle.js").await;
    assert_eq!(status, 200);
    assert!(
        head.to_ascii_lowercase()
            .contains("content-type: application/javascript")
    );
    assert!(body.contains("SwaggerUIBundle"));

    let mut secured = settings(0);
    secured.auth_token = Some("secret-token".to_string());
    let (_actor, addr) = spawn_with(secured).await;
    let (status, _, _) = http_get_raw(addr, "/openapi.json").await;
    assert_eq!(
        status, 200,
        "docs remain readable when node auth is enabled"
    );
    let (status, _, _) = http_get_raw(addr, "/docs").await;
    assert_eq!(
        status, 200,
        "docs UI remains readable when node auth is enabled"
    );
    let (status, _, _) = http_get_raw(addr, "/docs/assets/swagger-ui-bundle.js").await;
    assert_eq!(
        status, 200,
        "docs JS assets remain readable when node auth is enabled"
    );
    let (status, body) = http_get(addr, "/orders").await;
    assert_eq!(status, 401, "{body}");
}
