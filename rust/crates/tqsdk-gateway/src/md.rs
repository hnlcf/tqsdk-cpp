use std::time::Duration;

use serde_json::json;

use crate::config::MockMdFile;
use crate::hub::HubHandle;
use crate::td::TdHandle;

pub async fn run_mock(config: MockMdFile, hub: HubHandle, td: Option<TdHandle>) {
    let period = Duration::from_millis(config.interval_ms.max(20));
    let mut ticker = tokio::time::interval(period);
    ticker.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
    loop {
        ticker.tick().await;
        if let Some(td) = &td {
            td.set_price(config.symbol.clone(), config.price).await;
        }
        hub.publish_market(json!({
            "quotes": {
                config.symbol.clone(): {
                    "datetime": "2023-11-14 22:13:20.000000",
                    "last_price": config.price,
                    "volume": config.volume,
                    "upper_limit": config.price + 200.0,
                    "lower_limit": config.price - 200.0,
                    "bid_price1": config.price,
                    "ask_price1": config.price + 1.0,
                }
            }
        }))
        .await;
    }
}
