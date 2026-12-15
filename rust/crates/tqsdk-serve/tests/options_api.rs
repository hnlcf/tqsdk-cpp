use std::time::{SystemTime, UNIX_EPOCH};

use serde_json::{Value, json};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tqsdk_catalog::{Catalog, CatalogConfig, SourceConfig};
use tqsdk_domain::{MarketDataPatch, TradePatch};
use tqsdk_serve::{ActorHandle, ServeSettings, StatusUpdate, serve_listener_with_catalog};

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
    let body = serde_json::from_str(body).unwrap_or_else(|_| json!({ "raw": body }));
    (status, body)
}

fn future_symbol_json() -> (String, f64, f64) {
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .expect("clock")
        .as_secs_f64();
    let near = now + 30.0 * 86_400.0;
    let far = now + 60.0 * 86_400.0;
    let base = json!({
        "SHFE.rb2701": {
            "class": "FUTURE", "exchange_id": "SHFE", "ins_id": "rb2701",
            "product_id": "rb", "product_short_name": "螺纹",
            "last_price": 3800.0, "volume_multiple": 10, "price_decs": 0,
            "expire_datetime": far
        },
        "SHFE.rb2701C3700": {
            "class": "FUTURE_OPTION", "exchange_id": "SHFE", "ins_id": "rb2701C3700",
            "product_id": "rb_o", "product_short_name": "螺纹期权",
            "underlying_symbol": "SHFE.rb2701", "option_class": "CALL",
            "strike_price": 3700.0, "last_price": 180.0, "volume_multiple": 10,
            "price_decs": 0, "expire_datetime": near, "expired": false
        },
        "SHFE.rb2701P3700": {
            "class": "FUTURE_OPTION", "exchange_id": "SHFE", "ins_id": "rb2701P3700",
            "product_id": "rb_o", "product_short_name": "螺纹期权",
            "underlying_symbol": "SHFE.rb2701", "option_class": "PUT",
            "strike_price": 3700.0, "last_price": 30.0, "volume_multiple": 10,
            "price_decs": 0, "expire_datetime": near, "expired": false
        },
        "SHFE.rb2701C3800": {
            "class": "FUTURE_OPTION", "exchange_id": "SHFE", "ins_id": "rb2701C3800",
            "product_id": "rb_o", "product_short_name": "螺纹期权",
            "underlying_symbol": "SHFE.rb2701", "option_class": "CALL",
            "strike_price": 3800.0, "last_price": 110.0, "volume_multiple": 10,
            "price_decs": 0, "expire_datetime": near, "expired": false
        },
        "SHFE.rb2701P3800": {
            "class": "FUTURE_OPTION", "exchange_id": "SHFE", "ins_id": "rb2701P3800",
            "product_id": "rb_o", "product_short_name": "螺纹期权",
            "underlying_symbol": "SHFE.rb2701", "option_class": "PUT",
            "strike_price": 3800.0, "last_price": 95.0, "volume_multiple": 10,
            "price_decs": 0, "expire_datetime": near, "expired": false
        },
        "SHFE.rb2701C3900": {
            "class": "FUTURE_OPTION", "exchange_id": "SHFE", "ins_id": "rb2701C3900",
            "product_id": "rb_o", "product_short_name": "螺纹期权",
            "underlying_symbol": "SHFE.rb2701", "option_class": "CALL",
            "strike_price": 3900.0, "last_price": 60.0, "volume_multiple": 10,
            "price_decs": 0, "expire_datetime": near, "expired": false
        },
        "SHFE.rb2701P3900": {
            "class": "FUTURE_OPTION", "exchange_id": "SHFE", "ins_id": "rb2701P3900",
            "product_id": "rb_o", "product_short_name": "螺纹期权",
            "underlying_symbol": "SHFE.rb2701", "option_class": "PUT",
            "strike_price": 3900.0, "last_price": 140.0, "volume_multiple": 10,
            "price_decs": 0, "expire_datetime": near, "expired": false
        },
        "SHFE.rb2701C4000": {
            "class": "FUTURE_OPTION", "exchange_id": "SHFE", "ins_id": "rb2701C4000",
            "product_id": "rb_o", "product_short_name": "螺纹期权",
            "underlying_symbol": "SHFE.rb2701", "option_class": "CALL",
            "strike_price": 4000.0, "last_price": 40.0, "volume_multiple": 10,
            "price_decs": 0, "expire_datetime": far, "expired": false
        },
        "SHFE.rb2701P4000": {
            "class": "FUTURE_OPTION", "exchange_id": "SHFE", "ins_id": "rb2701P4000",
            "product_id": "rb_o", "product_short_name": "螺纹期权",
            "underlying_symbol": "SHFE.rb2701", "option_class": "PUT",
            "strike_price": 4000.0, "last_price": 190.0, "volume_multiple": 10,
            "price_decs": 0, "expire_datetime": far, "expired": false
        }
    });
    (base.to_string(), near, far)
}

async fn spawn_options_server() -> (std::net::SocketAddr, f64, f64) {
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .expect("clock")
        .as_nanos();
    let dir =
        std::env::temp_dir().join(format!("tqsdk-options-api-{}-{stamp}", std::process::id()));
    std::fs::create_dir_all(&dir).expect("temp dir");
    let (symbols_json, near, far) = future_symbol_json();
    let symbols_file = dir.join("symbol.json");
    std::fs::write(&symbols_file, symbols_json).expect("symbols");
    let catalog = Catalog::new(CatalogConfig {
        symbols: SourceConfig {
            enabled: true,
            file: symbols_file,
            url: String::new(),
            refresh_interval: std::time::Duration::from_secs(3600),
            initial_delay: std::time::Duration::ZERO,
        },
        continuous: SourceConfig {
            enabled: false,
            ..SourceConfig::continuous()
        },
        holidays: SourceConfig {
            enabled: false,
            ..SourceConfig::holidays()
        },
    });
    catalog.load_local().expect("catalog local");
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
    let actor = ActorHandle::spawn(settings(0), ipc);
    actor
        .apply_trade(
            TradePatch::from_value(&json!({
                "trade": {
                    "": {
                        "user": {
                            "accounts": {"CNY": {"currency": "CNY", "balance": 1000000.0, "available": 1000000.0}},
                            "orders": {}, "trades": {}, "positions": {}
                        }
                    }
                }
            })),
            true,
        )
        .await
        .expect("trade");
    actor
        .apply_market(MarketDataPatch::from_value(&json!({
            "quotes": {
                "SHFE.rb2701": {"datetime": "2026-12-15 09:00:00.000000", "last_price": 3800.0, "volume": 100},
                "SHFE.rb2701C3800": {"datetime": "2026-12-15 09:00:00.000000", "last_price": 110.0, "volume": 10},
                "SHFE.rb2701P3800": {"datetime": "2026-12-15 09:00:00.000000", "last_price": 95.0, "volume": 10}
            }
        })))
        .await
        .expect("market");
    actor
        .status(StatusUpdate::TradeFrame {
            seq: 1,
            ready: true,
        })
        .await
        .expect("trade status");
    actor
        .status(StatusUpdate::MarketFrame { seq: 1 })
        .await
        .expect("market status");
    let listener = TcpListener::bind("127.0.0.1:0").await.expect("bind");
    let addr = listener.local_addr().expect("addr");
    tokio::spawn(serve_listener_with_catalog(actor, listener, catalog));
    (addr, near, far)
}

#[tokio::test]
async fn option_chain_products_analytics_and_surface_work() {
    let (addr, near, far) = spawn_options_server().await;

    let (status, body) = http_get(addr, "/catalog/options/products").await;
    assert_eq!(status, 200, "{body}");
    let products = body["products"].as_array().expect("products");
    assert_eq!(products.len(), 1, "{body}");
    let product = &products[0];
    assert_eq!(product["exchange"], "SHFE");
    assert_eq!(product["product"], "rb");
    assert_eq!(product["product_name"], "螺纹期权");
    assert_eq!(product["underlying_symbol"], "SHFE.rb2701");
    assert_eq!(product["calls"], 3);
    assert_eq!(product["puts"], 3);
    assert_eq!(product["expiries"].as_array().map(Vec::len), Some(2));
    assert_eq!(body["catalog"]["loaded"], true);

    let (status, body) = http_get(addr, "/catalog/option-chain/SHFE.rb2701").await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["underlying"], "SHFE.rb2701");
    assert_eq!(body["underlying_contract"]["instrument_id"], "SHFE.rb2701");
    assert_eq!(body["underlying_quote"]["last_price"], 3800.0);
    assert!(
        (body["expire_datetime"].as_f64().unwrap_or(0.0) - near).abs() < 0.01,
        "{body}"
    );
    assert_eq!(body["product"], "rb");
    assert_eq!(body["product_name"], "螺纹期权");
    let calls = body["calls"].as_array().expect("calls");
    let puts = body["puts"].as_array().expect("puts");
    assert_eq!(calls.len(), 3, "{body}");
    assert_eq!(puts.len(), 3, "{body}");
    assert_eq!(calls[0]["strike_price"], 3700.0);
    assert_eq!(calls[1]["quote"]["last_price"], 110.0);
    assert_eq!(puts[0]["strike_price"], 3700.0);

    let (status, far_body) = http_get(
        addr,
        &format!("/catalog/option-chain/SHFE.rb2701?expire_datetime={far}"),
    )
    .await;
    assert_eq!(status, 200, "{far_body}");
    assert!(
        (far_body["expire_datetime"].as_f64().unwrap_or(0.0) - far).abs() < 0.01,
        "{far_body}"
    );
    assert_eq!(far_body["calls"].as_array().map(Vec::len), Some(1));
    assert_eq!(far_body["puts"].as_array().map(Vec::len), Some(1));

    let (status, body) = http_get(addr, "/catalog/option-chain/UNKNOWN.x").await;
    assert_eq!(status, 404, "{body}");

    let (status, body) = http_get(
        addr,
        "/option/analytics/SHFE.rb2701?spot=3800&rate=0.02&vol=0.2&window=1&model=european&steps=80",
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["underlying"], "SHFE.rb2701");
    assert_eq!(body["spot"], 3800.0);
    assert_eq!(body["model"], "european");
    assert_eq!(body["steps"], 80);
    assert_eq!(body["atm_strike"], 3800.0);
    let rows = body["rows"].as_array().expect("rows");
    assert_eq!(rows.len(), 6, "{body}");
    let atm_call = rows
        .iter()
        .find(|row| row["strike"] == 3800.0 && row["right"] == "CALL")
        .expect("atm call");
    assert!(atm_call["implied_volatility"].as_f64().unwrap_or(0.0) > 0.05);
    assert!(atm_call["price"].as_f64().unwrap_or(0.0) > 0.0);
    assert!(atm_call["greeks"]["delta"].as_f64().is_some());
    assert!(atm_call["time_to_expiry"].as_f64().unwrap_or(0.0) > 0.0);

    let (status, body) = http_get(
        addr,
        "/option/analytics/SHFE.rb2701?spot=3800&model=american&steps=40&window=1",
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["model"], "american");
    assert_eq!(body["rows"].as_array().map(Vec::len), Some(6));

    let (status, body) = http_get(addr, "/option/analytics/SHFE.rb2701?model=cubic&steps=40").await;
    assert_eq!(status, 400, "{body}");

    let (status, body) = http_get(addr, "/option/analytics/UNKNOWN.x").await;
    assert_eq!(status, 404, "{body}");

    let (status, body) = http_get(
        addr,
        "/option/surface/SHFE.rb2701?spot=3800&model=american&steps=40&window=1",
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["underlying"], "SHFE.rb2701");
    assert_eq!(body["spot"], 3800.0);
    assert_eq!(body["model"], "american");
    assert_eq!(body["steps"], 40);
    let expiries = body["expiries"].as_array().expect("expiries");
    assert_eq!(expiries.len(), 2, "{body}");
    assert_eq!(expiries[0]["atm_strike"], 3800.0);
    assert!(!expiries[0]["rows"].as_array().expect("rows").is_empty());
    assert!(
        expiries[1]["time_to_expiry"].as_f64().unwrap_or(0.0)
            > expiries[0]["time_to_expiry"].as_f64().unwrap_or(0.0)
    );
}

#[tokio::test]
async fn catalog_instruments_supports_search_filters_and_pagination() {
    let (addr, _near, _far) = spawn_options_server().await;

    let (status, body) = http_get(addr, "/catalog/instruments?q=rb&limit=1").await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["count"], 9, "{body}");
    assert_eq!(body["instruments"].as_array().map(Vec::len), Some(1));
    assert_eq!(body["instruments"][0]["instrument_id"], "SHFE.rb2701");
    assert_eq!(body["instruments"][0]["product"], "rb");
    assert_eq!(body["instruments"][0]["class"], "FUTURE");
    assert_eq!(body["catalog"]["loaded"], true);

    let (status, body) = http_get(
        addr,
        "/catalog/instruments?classes=FUTURE&exchange=SHFE&product=rb&limit=10",
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["count"], 1, "{body}");
    assert_eq!(body["instruments"][0]["instrument_id"], "SHFE.rb2701");

    let (status, body) = http_get(
        addr,
        "/catalog/instruments?classes=FUTURE_OPTION&underlying=SHFE.rb2701&limit=2&offset=2",
    )
    .await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["count"], 8, "{body}");
    let paged = body["instruments"].as_array().expect("paged");
    assert_eq!(paged.len(), 2);
    assert_ne!(paged[0]["instrument_id"], paged[1]["instrument_id"]);

    let (status, body) = http_get(addr, "/catalog/instruments?q=rb2701&limit=100").await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["count"], 9, "{body}");
    assert_eq!(body["instruments"][0]["instrument_id"], "SHFE.rb2701");

    let (status, body) =
        http_get(addr, "/catalog/instruments?q=%E8%9E%BA%E7%BA%B9&limit=100").await;
    assert_eq!(status, 200, "{body}");
    assert_eq!(body["count"], 9, "{body}");
}
