use std::net::SocketAddr;
use std::time::Duration;

use serde_json::{Value, json};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::mpsc;
use tqsdk_domain::{MarketDataPatch, TradePatch};
use tqsdk_ipc::{
    CommandAckBody, CommandBody, Direction, IpcOutbound, Offset, ServiceRequest, ServiceResponse,
};
use tqsdk_serve::{ActorHandle, ServeSettings, StatusUpdate, serve_listener};

enum Captured {
    Command(CommandBody),
    Service(ServiceRequest),
}

fn settings() -> ServeSettings {
    ServeSettings {
        account_ids: vec!["default".to_string()],
        primary_account: "default".to_string(),
        default_account: "default".to_string(),
        symbols: Vec::new(),
        archive_url: "http://127.0.0.1:1".to_string(),
        ..ServeSettings::default()
    }
}

async fn spawn_backend() -> (ActorHandle, SocketAddr, mpsc::UnboundedReceiver<Captured>) {
    let (ipc, mut ipc_rx) = tqsdk_ipc::channel();
    let (captured_tx, captured_rx) = mpsc::unbounded_channel();
    tokio::spawn(async move {
        while let Some(item) = ipc_rx.recv().await {
            match item {
                IpcOutbound::Command { body, reply } => {
                    let _ = captured_tx.send(Captured::Command(body.clone()));
                    let _ = reply.send(Ok(CommandAckBody {
                        success: true,
                        order_id: body.rid().to_string(),
                        error_msg: String::new(),
                    }));
                }
                IpcOutbound::Service { body, reply } => {
                    let fail =
                        body.method == "settlement.confirm" && body.params["trading_day"] == "fail";
                    let result = if fail {
                        json!({})
                    } else {
                        json!({"service": body.service, "method": body.method})
                    };
                    let error = if fail {
                        "mock service failed".to_string()
                    } else {
                        String::new()
                    };
                    let rid = body.rid;
                    let _ = captured_tx.send(Captured::Service(body));
                    let _ = reply.send(Ok(ServiceResponse {
                        rid,
                        ok: !fail,
                        result,
                        error,
                    }));
                }
                IpcOutbound::Subscribe(_) => {}
            }
        }
    });
    let actor = ActorHandle::spawn(settings(), ipc);
    let listener = TcpListener::bind("127.0.0.1:0").await.expect("bind");
    let addr = listener.local_addr().expect("addr");
    tokio::spawn(serve_listener(actor.clone(), listener));
    (actor, addr, captured_rx)
}

async fn http(addr: SocketAddr, method: &str, path: &str, body: Option<&Value>) -> (u16, Value) {
    let mut stream = TcpStream::connect(addr).await.expect("connect");
    let payload = body.map(Value::to_string).unwrap_or_default();
    let mut request =
        format!("{method} {path} HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n");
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
    let (head, body) = text.split_once("\r\n\r\n").unwrap_or(("", ""));
    let status = head
        .lines()
        .next()
        .and_then(|line| line.split_whitespace().nth(1))
        .and_then(|value| value.parse().ok())
        .unwrap_or(0);
    (status, serde_json::from_str(body).unwrap_or(Value::Null))
}

async fn seed(actor: &ActorHandle, trade: Value, quotes: Value) {
    actor
        .apply_trade(TradePatch::from_value(&trade), true)
        .await
        .expect("trade state");
    actor
        .status(StatusUpdate::TradeFrame {
            seq: 1,
            ready: true,
        })
        .await
        .expect("trade status");
    actor
        .apply_market(MarketDataPatch::from_value(&json!({"quotes": quotes})))
        .await
        .expect("quotes");
    actor
        .status(StatusUpdate::MarketFrame { seq: 1 })
        .await
        .expect("market status");
}

fn account_state(positions: Value, orders: Value) -> Value {
    json!({
        "trade": {
            "": {
                "user": {
                    "accounts": {
                        "CNY": {
                            "currency": "CNY",
                            "balance": 1_000_000.0,
                            "available": 1_000_000.0
                        }
                    },
                    "positions": positions,
                    "orders": orders,
                    "trades": {}
                }
            }
        }
    })
}

fn quotes() -> Value {
    json!({
        "SHFE.rb2701": {
            "datetime": "2023-11-14 22:13:20.000000",
            "last_price": 3800.0,
            "bid_price1": 3799.0,
            "ask_price1": 3801.0,
            "volume": 42
        },
        "SHFE.rb2705": {
            "datetime": "2023-11-14 22:13:21.000000",
            "last_price": 4200.0,
            "bid_price1": 4199.0,
            "ask_price1": 4201.0,
            "volume": 43
        }
    })
}

async fn next_command(rx: &mut mpsc::UnboundedReceiver<Captured>) -> CommandBody {
    loop {
        let captured = tokio::time::timeout(Duration::from_secs(2), rx.recv())
            .await
            .expect("command timeout")
            .expect("capture channel closed");
        if let Captured::Command(command) = captured {
            return command;
        }
    }
}

async fn next_service(rx: &mut mpsc::UnboundedReceiver<Captured>) -> ServiceRequest {
    loop {
        let captured = tokio::time::timeout(Duration::from_secs(2), rx.recv())
            .await
            .expect("service timeout")
            .expect("capture channel closed");
        if let Captured::Service(request) = captured {
            return request;
        }
    }
}

fn assert_insert(
    command: CommandBody,
    symbol: &str,
    direction: Direction,
    offset: Offset,
    volume: u64,
    price: f64,
) {
    match command {
        CommandBody::InsertOrder { insert, .. } => {
            assert_eq!(insert.instrument_id, symbol);
            assert_eq!(insert.direction, direction);
            assert_eq!(insert.offset, offset);
            assert_eq!(insert.volume, volume);
            assert_eq!(insert.limit_price, Some(price));
        }
        other => panic!("expected insert order, got {other:?}"),
    }
}

fn assert_cancel(command: CommandBody, order_id: &str) {
    match command {
        CommandBody::CancelOrder { cancel, .. } => {
            assert_eq!(cancel.order_id, order_id);
        }
        other => panic!("expected cancel order, got {other:?}"),
    }
}

#[tokio::test]
async fn flatten_roll_and_reverse_generate_expected_orders() {
    let long_position = json!({
        "SHFE.rb2701": {
            "instrument_id": "SHFE.rb2701",
            "volume_long": 2,
            "volume_long_today": 2,
            "volume_long_his": 0,
            "volume_short": 0,
            "volume_short_today": 0,
            "volume_short_his": 0
        }
    });

    let (actor, addr, mut rx) = spawn_backend().await;
    seed(
        &actor,
        account_state(long_position.clone(), json!({})),
        quotes(),
    )
    .await;
    let (status, body) = http(
        addr,
        "POST",
        "/positions/flatten",
        Some(&json!({"symbol": "SHFE.rb2701"})),
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body[0]["success"], true);
    assert_eq!(body[0]["order_ids"].as_array().map(Vec::len), Some(1));
    assert_insert(
        next_command(&mut rx).await,
        "SHFE.rb2701",
        Direction::SELL,
        Offset::CLOSE,
        2,
        3799.0,
    );

    let (actor, addr, mut rx) = spawn_backend().await;
    seed(
        &actor,
        account_state(long_position.clone(), json!({})),
        quotes(),
    )
    .await;
    let (status, body) = http(
        addr,
        "POST",
        "/positions/roll",
        Some(&json!({
            "from_symbol": "SHFE.rb2701",
            "to_symbol": "SHFE.rb2705",
            "volume": 1
        })),
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body[0]["success"], true);
    assert_eq!(body[0]["order_ids"].as_array().map(Vec::len), Some(2));
    assert_insert(
        next_command(&mut rx).await,
        "SHFE.rb2701",
        Direction::SELL,
        Offset::CLOSE,
        1,
        3799.0,
    );
    assert_insert(
        next_command(&mut rx).await,
        "SHFE.rb2705",
        Direction::BUY,
        Offset::OPEN,
        1,
        4201.0,
    );

    let (actor, addr, mut rx) = spawn_backend().await;
    seed(&actor, account_state(long_position, json!({})), quotes()).await;
    let (status, body) = http(
        addr,
        "POST",
        "/positions/reverse",
        Some(&json!({"symbol": "SHFE.rb2701"})),
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body[0]["success"], true);
    assert_eq!(body[0]["order_ids"].as_array().map(Vec::len), Some(2));
    assert_insert(
        next_command(&mut rx).await,
        "SHFE.rb2701",
        Direction::SELL,
        Offset::CLOSE,
        2,
        3799.0,
    );
    assert_insert(
        next_command(&mut rx).await,
        "SHFE.rb2701",
        Direction::SELL,
        Offset::OPEN,
        2,
        3799.0,
    );
}

#[tokio::test]
async fn cancel_all_cancels_only_alive_orders() {
    let orders = json!({
        "o1": {"status": "ALIVE", "is_dead": false, "instrument_id": "SHFE.rb2701"},
        "o2": {"status": "ALIVE", "is_dead": false, "instrument_id": "SHFE.rb2705"},
        "o3": {"status": "FINISHED", "is_dead": true, "instrument_id": "SHFE.rb2701"}
    });
    let (actor, addr, mut rx) = spawn_backend().await;
    seed(&actor, account_state(json!({}), orders), quotes()).await;
    let (status, body) = http(addr, "POST", "/orders/cancel-all", None).await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body[0]["success"], true);
    assert!(
        body[0]["order_ids"]
            .as_array()
            .is_some_and(|ids| ids.len() == 2),
        "{body}"
    );
    assert_cancel(next_command(&mut rx).await, "o1");
    assert_cancel(next_command(&mut rx).await, "o2");
}

#[tokio::test]
async fn target_order_and_iceberg_tasks_manage_children_and_deletion() {
    let (actor, addr, mut rx) = spawn_backend().await;
    seed(&actor, account_state(json!({}), json!({})), quotes()).await;

    let (status, body) = http(
        addr,
        "POST",
        "/task/target",
        Some(&json!({"symbol": "SHFE.rb2701", "mode": "CUSTOM", "target_volume": 1})),
    )
    .await;
    assert_eq!(status, 400, "{body}");

    let (status, body) = http(
        addr,
        "POST",
        "/task/target",
        Some(&json!({
            "symbol": "SHFE.rb2701",
            "target_volume": 1,
            "mode": "ACTIVE",
            "max_volume": 1
        })),
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["success"], true);
    let target_id = body["task_id"].as_str().expect("target id").to_string();
    assert_insert(
        next_command(&mut rx).await,
        "SHFE.rb2701",
        Direction::BUY,
        Offset::OPEN,
        1,
        3801.0,
    );
    let (status, tasks) = http(addr, "GET", "/tasks", None).await;
    assert_eq!(status, 200);
    assert_eq!(tasks["targets"].as_array().map(Vec::len), Some(1));
    assert_eq!(tasks["targets"][0]["task_id"], target_id.as_str());

    let (status, body) = http(
        addr,
        "POST",
        "/task/target",
        Some(&json!({
            "symbol": "SHFE.rb2701",
            "target_volume": 2,
            "mode": "PASSIVE",
            "max_volume": 1
        })),
    )
    .await;
    assert_eq!(status, 200, "{body}");
    let second_target = body["task_id"].as_str().expect("target id").to_string();
    let place_order = next_command(&mut rx).await;
    let order_id = match &place_order {
        CommandBody::InsertOrder { rid, insert } => {
            assert_eq!(insert.direction, Direction::BUY);
            assert_eq!(insert.volume, 1);
            assert_eq!(insert.limit_price, Some(3799.0));
            rid.clone()
        }
        other => panic!("expected insert, got {other:?}"),
    };

    let (status, body) = http(
        addr,
        "DELETE",
        &format!("/task/target/{second_target}"),
        None,
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["success"], true);
    assert_cancel(next_command(&mut rx).await, &order_id);

    let (status, body) = http(
        addr,
        "POST",
        "/task/order",
        Some(&json!({
            "order": {
                "instrument_id": "SHFE.rb2701",
                "direction": "BUY",
                "offset": "OPEN",
                "price_type": "LIMIT",
                "limit_price": 3700.0,
                "volume": 2
            }
        })),
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["success"], true);
    let order_task = body["task_id"].as_str().expect("order task id").to_string();
    let child = next_command(&mut rx).await;
    let child_id = match &child {
        CommandBody::InsertOrder { rid, insert } => {
            assert_eq!(insert.volume, 2);
            assert_eq!(insert.limit_price, Some(3700.0));
            rid.clone()
        }
        other => panic!("expected insert, got {other:?}"),
    };
    let (status, tasks) = http(addr, "GET", "/tasks", None).await;
    assert_eq!(status, 200);
    assert_eq!(tasks["orders"].as_array().map(Vec::len), Some(1));
    let (status, body) = http(addr, "DELETE", &format!("/task/order/{order_task}"), None).await;
    assert_eq!(status, 200, "{body}");
    assert_cancel(next_command(&mut rx).await, &child_id);

    let (status, body) = http(
        addr,
        "POST",
        "/algo",
        Some(&json!({
            "order": {
                "instrument_id": "SHFE.rb2701",
                "direction": "BUY",
                "offset": "OPEN",
                "price_type": "LIMIT",
                "limit_price": 3799.0,
                "volume": 2
            },
            "algo": "ICEBERG",
            "price_mode": "PASSIVE",
            "display_volume": 1,
            "max_children": 2
        })),
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["success"], true);
    let algo_id = body["task_id"].as_str().expect("algo id").to_string();
    let algo_child = next_command(&mut rx).await;
    let algo_order_id = match &algo_child {
        CommandBody::InsertOrder { rid, insert } => {
            assert_eq!(insert.volume, 1);
            assert_eq!(insert.limit_price, Some(3799.0));
            rid.clone()
        }
        other => panic!("expected insert, got {other:?}"),
    };
    let (status, algos) = http(addr, "GET", "/algos", None).await;
    assert_eq!(status, 200, "{algos}");
    assert_eq!(algos["algos"].as_array().map(Vec::len), Some(1));
    assert_eq!(algos["algos"][0]["status"], "RUNNING");
    let (status, body) = http(addr, "DELETE", &format!("/algo/{algo_id}"), None).await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["success"], true);
    assert_cancel(next_command(&mut rx).await, &algo_order_id);
}

#[tokio::test]
async fn settlement_and_transfer_routes_proxy_to_account_service() {
    let (actor, addr, mut rx) = spawn_backend().await;
    seed(&actor, account_state(json!({}), json!({})), quotes()).await;

    let (status, body) = http(addr, "GET", "/settlement?trading_day=20261214", None).await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["method"], "settlement.query");
    let request = next_service(&mut rx).await;
    assert_eq!(request.service, "ctp_account");
    assert_eq!(request.method, "settlement.query");
    assert_eq!(request.params["trading_day"], "20261214");

    let (status, body) = http(
        addr,
        "GET",
        "/settlement/confirm-status?trading_day=20261214",
        None,
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["method"], "settlement.confirm_status");
    let request = next_service(&mut rx).await;
    assert_eq!(request.method, "settlement.confirm_status");
    assert_eq!(request.params["trading_day"], "20261214");

    let (status, body) = http(
        addr,
        "POST",
        "/settlement/confirm",
        Some(&json!({"trading_day": "20261214"})),
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["method"], "settlement.confirm");
    let request = next_service(&mut rx).await;
    assert_eq!(request.method, "settlement.confirm");
    assert_eq!(request.params["trading_day"], "20261214");

    let (status, body) = http(
        addr,
        "POST",
        "/settlement/confirm",
        Some(&json!({"trading_day": "fail"})),
    )
    .await;
    assert_eq!(status, 502, "{body}");
    assert_eq!(body["error"], "mock service failed");
    let request = next_service(&mut rx).await;
    assert_eq!(request.method, "settlement.confirm");
    assert_eq!(request.params["trading_day"], "fail");

    let (status, body) = http(addr, "GET", "/transfer/banks", None).await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["method"], "transfer.banks");
    assert_eq!(next_service(&mut rx).await.method, "transfer.banks");

    let (status, body) = http(addr, "GET", "/transfer/registration?bank_id=ICBC", None).await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["method"], "transfer.registration");
    let request = next_service(&mut rx).await;
    assert_eq!(request.method, "transfer.registration");
    assert_eq!(request.params["bank_id"], "ICBC");

    let (status, body) = http(addr, "GET", "/transfer/serial?bank_id=ICBC", None).await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["method"], "transfer.serial");
    let request = next_service(&mut rx).await;
    assert_eq!(request.method, "transfer.serial");
    assert_eq!(request.params["bank_id"], "ICBC");

    let (status, body) = http(
        addr,
        "POST",
        "/transfer/balance",
        Some(&json!({
            "bank_id": "ICBC",
            "bank_account": "6222",
            "bank_password": "bank-secret",
            "customer_name": "tester"
        })),
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["method"], "transfer.bank_balance");
    let request = next_service(&mut rx).await;
    assert_eq!(request.method, "transfer.bank_balance");
    assert_eq!(request.params["bank_account"], "6222");
    assert_eq!(request.params["bank_password"], "bank-secret");

    let transfer = json!({
        "direction": "bank_to_future",
        "bank_id": "ICBC",
        "bank_account": "6222",
        "bank_password": "bank-secret",
        "amount": 1000.0,
        "idempotency_key": "transfer-key-1"
    });
    let (status, body) = http(addr, "POST", "/transfer", Some(&transfer)).await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["method"], "transfer.submit");
    assert_eq!(body["idempotency_key"], "transfer-key-1");
    let request = next_service(&mut rx).await;
    assert_eq!(request.method, "transfer.submit");
    assert_eq!(request.params["direction"], "bank_to_future");
    assert_eq!(request.params["amount"], 1000.0);
    assert_eq!(request.params["bank_password"], "bank-secret");

    let (status, replay) = http(addr, "POST", "/transfer", Some(&transfer)).await;
    assert_eq!(status, 200, "{replay}");
    assert_eq!(replay["idempotency_key"], "transfer-key-1");
    assert!(
        rx.try_recv().is_err(),
        "idempotent replay must not call the account service again"
    );
    let conflict = json!({
        "direction": "bank_to_future",
        "bank_id": "ICBC",
        "bank_account": "6222",
        "bank_password": "bank-secret",
        "amount": 2000.0,
        "idempotency_key": "transfer-key-1"
    });
    let (status, body) = http(addr, "POST", "/transfer", Some(&conflict)).await;
    assert_eq!(status, 409, "{body}");

    for invalid in [
        json!({
            "direction": "bank_to_future",
            "bank_id": "ICBC", "bank_account": "6222", "bank_password": "x", "amount": 1.0
        }),
        json!({
            "direction": "bank_to_future",
            "bank_id": "ICBC", "bank_account": "6222", "bank_password": "x",
            "amount": 0.0, "idempotency_key": "k"
        }),
        json!({
            "direction": "bank_to_future",
            "bank_id": "ICBC", "bank_account": "6222",
            "amount": 1.0, "idempotency_key": "k"
        }),
    ] {
        let (status, body) = http(addr, "POST", "/transfer", Some(&invalid)).await;
        assert_eq!(status, 400, "{body}");
    }

    let (status, body) = http(addr, "GET", "/transfer/limits", None).await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["daily_used"], 1000.0);
}

#[tokio::test]
async fn pre_insert_reports_funding_and_position_limits() {
    let (actor, addr, _rx) = spawn_backend().await;
    let poor = json!({
        "trade": {
            "": {
                "user": {
                    "accounts": {
                        "CNY": {"currency": "CNY", "balance": 10.0, "available": 10.0}
                    },
                    "positions": {},
                    "orders": {},
                    "trades": {}
                }
            }
        }
    });
    seed(&actor, poor, quotes()).await;
    let (status, body) = http(
        addr,
        "POST",
        "/pre-insert",
        Some(&json!({
            "instrument_id": "SHFE.rb2701",
            "direction": "BUY",
            "offset": "OPEN",
            "price_type": "LIMIT",
            "limit_price": 3800.0,
            "volume": 1
        })),
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body[0]["ok"], false);
    assert_eq!(body[0]["error"], "insufficient available funds");
    assert_eq!(body[0]["max_volume"], 0);

    let position = json!({
        "SHFE.rb2701": {
            "instrument_id": "SHFE.rb2701",
            "volume_long": 1,
            "volume_long_today": 1,
            "volume_short": 0
        }
    });
    seed(&actor, account_state(position, json!({})), quotes()).await;
    let (status, body) = http(
        addr,
        "POST",
        "/pre-insert",
        Some(&json!({
            "instrument_id": "SHFE.rb2701",
            "direction": "SELL",
            "offset": "CLOSE",
            "price_type": "LIMIT",
            "limit_price": 3800.0,
            "volume": 2
        })),
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body[0]["ok"], false);
    assert_eq!(body[0]["error"], "insufficient position");
    assert_eq!(body[0]["max_volume"], 1);

    let (status, body) = http(
        addr,
        "POST",
        "/pre-insert",
        Some(&json!({
            "instrument_id": "SHFE.rb2701",
            "direction": "SELL",
            "offset": "CLOSE",
            "price_type": "LIMIT",
            "limit_price": 3800.0,
            "volume": 1
        })),
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body[0]["ok"], true);
    assert_eq!(body[0]["max_volume"], 1);
}
