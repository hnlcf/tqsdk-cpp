use serde_json::json;
use tqsdk_gateway::hub::HubHandle;

#[tokio::test]
async fn hub_replays_from_requested_sequence() {
    let hub = HubHandle::spawn();
    let epoch = {
        let plan = hub.resume(String::new(), 0, 1).await;
        assert_eq!(plan.ack.error, "epoch changed");
        plan.ack.epoch
    };
    hub.publish_market(json!({"quotes": {"SHFE.rb2701": {"last_price": 3800.0}}}))
        .await;
    hub.publish_trade(json!({"trade": {}})).await;
    let plan = hub.resume(epoch.clone(), 1, 1).await;
    assert!(plan.ack.error.is_empty());
    assert_eq!(plan.md_frames.len(), 1);
    assert_eq!(plan.td_frames.len(), 1);
    assert_eq!(plan.md_frames[0]["meta"]["epoch"], epoch);
}
