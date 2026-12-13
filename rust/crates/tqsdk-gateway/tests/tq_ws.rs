use serde_json::json;
use tqsdk_gateway::tq_ws::TqWs;

#[tokio::test]
#[allow(deprecated)]
#[ignore = "requires network access to the TQ market-data endpoint"]
async fn tq_market_data_endpoint_negotiates_compression() {
    let _ = rustls::crypto::ring::default_provider().install_default();
    let mut ws = TqWs::connect(
        "free-openmd.shinnytech.com",
        443,
        "/t/md/front/mobile",
        None,
    )
    .await
    .expect("connect");
    ws.send_json(&json!({"aid": "subscribe_quote", "ins_list": "SHFE.rb2701"}))
        .await
        .expect("subscribe");
    ws.send_json(&json!({"aid": "peek_message"}))
        .await
        .expect("peek");
    let mut seen_data = false;
    for _ in 0..8 {
        let value = tokio::time::timeout(std::time::Duration::from_secs(8), ws.recv_json())
            .await
            .expect("timeout")
            .expect("frame");
        if value["aid"] == "rtn_data" {
            seen_data = true;
            break;
        }
        ws.send_json(&json!({"aid": "peek_message"}))
            .await
            .expect("peek");
    }
    assert!(seen_data);
}
