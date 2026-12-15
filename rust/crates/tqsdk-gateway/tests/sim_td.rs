use std::collections::BTreeMap;

use tqsdk_gateway::config::SimTdFile;
use tqsdk_gateway::hub::HubHandle;
use tqsdk_gateway::td::{SimTdHandle, TdHandle};
use tqsdk_ipc::{Direction, InsertOrderBody, Offset, PriceType, TimeCondition, VolumeCondition};

fn sim_config() -> SimTdFile {
    let mut specs = BTreeMap::new();
    specs.insert(
        "SHFE.rb2701".to_string(),
        tqsdk_gateway::config::SimSpecFile {
            volume_multiple: 10.0,
            price_tick: 1.0,
            margin_rate: 0.1,
        },
    );
    let mut last_prices = BTreeMap::new();
    last_prices.insert("SHFE.rb2701".to_string(), 3800.0);
    SimTdFile {
        initial_balance: 1_000_000.0,
        specs,
        last_prices,
    }
}

fn order(price: Option<f64>, volume: u64) -> InsertOrderBody {
    InsertOrderBody {
        instrument_id: "SHFE.rb2701".to_string(),
        exchange_id: String::new(),
        direction: Direction::BUY,
        offset: Offset::OPEN,
        price_type: if price.is_some() {
            PriceType::LIMIT
        } else {
            PriceType::ANY
        },
        limit_price: price,
        time_cond: TimeCondition::GFD,
        volume_cond: VolumeCondition::ANY,
        advanced: Default::default(),
        offset_leg2: String::new(),
        volume,
        min_volume: 0,
    }
}

#[tokio::test]
async fn sim_td_rests_cancels_and_fills() {
    let hub = HubHandle::spawn();
    let td = TdHandle::Sim(SimTdHandle::spawn(sim_config(), hub));

    let ack = td.insert("r1".to_string(), order(Some(3000.0), 1)).await;
    assert!(ack.success);
    let snapshot = td.snapshot().await.0;
    assert_eq!(
        snapshot["trade"][""]["user"]["orders"]["r1"]["status"],
        "ALIVE"
    );

    let ack = td
        .cancel(tqsdk_ipc::CancelOrderBody {
            order_id: "r1".to_string(),
            exchange_order_id: String::new(),
        })
        .await;
    assert!(ack.success);

    let ack = td.insert("r2".to_string(), order(None, 2)).await;
    assert!(ack.success);
    let snapshot = td.snapshot().await.0;
    let user = &snapshot["trade"][""]["user"];
    assert_eq!(user["positions"]["SHFE.rb2701"]["volume_long"], 2);
    assert_eq!(user["trades"]["trade_0"]["volume"], 2);
    assert_eq!(user["orders"]["r2"]["status"], "FINISHED");
    assert_eq!(user["accounts"]["CNY"]["margin"], 7600.0);
    assert_eq!(user["accounts"]["CNY"]["available"], 992400.0);
    let insert_ns = user["orders"]["r2"]["insert_date_time"]
        .as_i64()
        .expect("order insert_date_time");
    assert!(insert_ns > 1_700_000_000_000_000_000);
    let trade_ns = user["trades"]["trade_0"]["trade_date_time"]
        .as_i64()
        .expect("trade trade_date_time");
    assert!(trade_ns > 1_700_000_000_000_000_000);
    assert_eq!(insert_ns, trade_ns);
}
