use serde_json::json;
use tqsdk_gateway::tq_ws::TqWs;

#[allow(deprecated)]
async fn connect() -> TqWs {
    let _ = rustls::crypto::ring::default_provider().install_default();
    TqWs::connect(
        "free-openmd.shinnytech.com",
        443,
        "/t/md/front/mobile",
        None,
    )
    .await
    .expect("connect")
}

#[tokio::test]
#[allow(deprecated)]
#[ignore = "network"]
async fn no_extra_peek_after_data_keeps_socket_open() {
    let mut ws = connect().await;
    ws.send_json(&json!({"aid":"subscribe_quote","ins_list":"SHFE.rb2701"}))
        .await
        .unwrap();
    ws.send_json(&json!({"aid":"peek_message"})).await.unwrap();
    for _ in 0..3 {
        let value = tokio::time::timeout(std::time::Duration::from_secs(5), ws.recv_json())
            .await
            .unwrap()
            .unwrap();
        eprintln!("got {}", value["aid"]);
        if value["aid"] == "rsp_login" {
            ws.send_json(&json!({"aid":"peek_message"})).await.unwrap();
        }
        if value["aid"] == "rtn_data" {
            break;
        }
    }
    tokio::time::sleep(std::time::Duration::from_secs(2)).await;
    match tokio::time::timeout(std::time::Duration::from_secs(1), ws.recv_json()).await {
        Ok(Ok(value)) => panic!("unexpected message after data: {}", value["aid"]),
        Ok(Err(error)) => panic!("socket closed: {error}"),
        Err(_) => {}
    }
}

#[tokio::test]
#[allow(deprecated)]
#[ignore = "network"]
async fn extra_peek_after_data_behavior() {
    let mut ws = connect().await;
    ws.send_json(&json!({"aid":"subscribe_quote","ins_list":"SHFE.rb2701"}))
        .await
        .unwrap();
    ws.send_json(&json!({"aid":"peek_message"})).await.unwrap();
    for _ in 0..3 {
        let value = tokio::time::timeout(std::time::Duration::from_secs(5), ws.recv_json())
            .await
            .unwrap()
            .unwrap();
        eprintln!("got {}", value["aid"]);
        if value["aid"] == "rsp_login" {
            ws.send_json(&json!({"aid":"peek_message"})).await.unwrap();
        }
        if value["aid"] == "rtn_data" {
            ws.send_json(&json!({"aid":"peek_message"})).await.unwrap();
            break;
        }
    }
    tokio::time::sleep(std::time::Duration::from_secs(1)).await;
    match tokio::time::timeout(std::time::Duration::from_secs(2), ws.recv_json()).await {
        Ok(Ok(value)) => eprintln!("message: {}", value["aid"]),
        Ok(Err(error)) => eprintln!("closed: {error}"),
        Err(_) => eprintln!("idle"),
    }
}
