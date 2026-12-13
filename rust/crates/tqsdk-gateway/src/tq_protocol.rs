use serde::{Deserialize, Serialize};
use serde_json::Value;

use tqsdk_ipc::{Direction, Offset, PriceType, TimeCondition, VolumeCondition};

/// Typed envelope for the messages that the Rust gateway understands.
///
/// `#[serde(other)]` keeps unknown TQ frames representable without turning the
/// gateway into a stringly-typed `Value` dispatcher. Unknown frames are ignored
/// at the adapter boundary; adding support for one is a new enum variant, not a
/// new string comparison.
#[allow(dead_code)]
#[derive(Debug, Clone, Deserialize)]
#[serde(tag = "aid")]
pub enum TqMessage {
    #[serde(rename = "rtn_data")]
    RtnData {
        #[serde(default)]
        data: Vec<Value>,
    },
    #[serde(rename = "rsp_login")]
    RspLogin {
        #[serde(default)]
        code: i64,
        #[serde(default)]
        msg: String,
    },
    #[serde(rename = "rtn_brokers")]
    RtnBrokers {
        #[serde(default)]
        brokers: Value,
    },
    #[serde(rename = "rsp_quotes")]
    RspQuotes {
        #[serde(default)]
        quotes: Value,
    },
    #[serde(rename = "notify")]
    Notify {
        #[serde(default)]
        notify: Value,
    },
    #[serde(other)]
    Unknown,
}

/// Typed outbound TQ request. Field names and spacing are part of the TQ wire
/// contract; `serde(tag = "aid")` keeps the discriminator in the same place.
#[derive(Debug, Clone, Serialize)]
#[serde(tag = "aid", rename_all = "snake_case")]
pub enum TqRequest {
    SubscribeQuote {
        ins_list: String,
    },
    PeekMessage,
    SetChart {
        chart_id: String,
        ins_list: String,
        duration: i64,
        view_width: i64,
        #[serde(skip_serializing_if = "Option::is_none")]
        focus_datetime: Option<i64>,
        #[serde(skip_serializing_if = "Option::is_none")]
        focus_position: Option<i64>,
    },
    ReqLogin {
        bid: String,
        user_name: String,
        password: String,
        client_app_id: String,
        #[serde(skip_serializing_if = "Option::is_none")]
        broker_id: Option<String>,
        #[serde(skip_serializing_if = "Option::is_none")]
        front: Option<String>,
    },
    ConfirmSettlement,
    InsertOrder {
        user_id: String,
        order_id: String,
        exchange_id: String,
        instrument_id: String,
        direction: Direction,
        offset: Offset,
        volume: u64,
        price_type: PriceType,
        #[serde(skip_serializing_if = "Option::is_none")]
        limit_price: Option<f64>,
        time_condition: TimeCondition,
        volume_condition: VolumeCondition,
        #[serde(skip_serializing_if = "Option::is_none")]
        offset_leg2: Option<String>,
    },
    CancelOrder {
        user_id: String,
        order_id: String,
    },
}

impl TqRequest {
    pub fn to_value(&self) -> Result<Value, serde_json::Error> {
        serde_json::to_value(self)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_rtn_data_without_string_switch() {
        let message: TqMessage = serde_json::from_value(serde_json::json!({
            "aid": "rtn_data",
            "data": [{"quotes": {"SHFE.rb2701": {"last_price": 3800.0}}}]
        }))
        .expect("message");
        match message {
            TqMessage::RtnData { data } => assert_eq!(data.len(), 1),
            other => panic!("unexpected {other:?}"),
        }
    }

    #[test]
    fn keeps_unknown_frames_as_unknown() {
        let message: TqMessage =
            serde_json::from_value(serde_json::json!({"aid": "heartbeat"})).expect("message");
        assert!(matches!(message, TqMessage::Unknown));
    }

    #[test]
    fn parses_login_error_code() {
        let message: TqMessage = serde_json::from_value(serde_json::json!({
            "aid": "rsp_login", "code": 3, "msg": "bad password"
        }))
        .expect("message");
        assert!(matches!(message, TqMessage::RspLogin { code: 3, .. }));
    }
}

#[cfg(test)]
mod request_tests {
    use super::*;

    #[test]
    fn request_wire_names_are_exact() {
        assert_eq!(
            TqRequest::PeekMessage.to_value().expect("value"),
            serde_json::json!({"aid": "peek_message"})
        );
        assert_eq!(
            TqRequest::SubscribeQuote {
                ins_list: "SHFE.rb2701".into()
            }
            .to_value()
            .expect("value"),
            serde_json::json!({"aid": "subscribe_quote", "ins_list": "SHFE.rb2701"})
        );
        assert_eq!(
            TqRequest::ConfirmSettlement.to_value().expect("value"),
            serde_json::json!({"aid": "confirm_settlement"})
        );
    }

    #[test]
    fn set_chart_omits_absent_focus() {
        let value = TqRequest::SetChart {
            chart_id: "chart".into(),
            ins_list: "SHFE.rb2701".into(),
            duration: 60_000_000_000,
            view_width: 200,
            focus_datetime: None,
            focus_position: None,
        }
        .to_value()
        .expect("value");
        assert_eq!(value["aid"], "set_chart");
        assert!(value.get("focus_datetime").is_none());
    }

    #[test]
    fn insert_order_uses_typed_enum_wire_values() {
        let value = TqRequest::InsertOrder {
            user_id: "u".into(),
            order_id: "rid".into(),
            exchange_id: "SHFE".into(),
            instrument_id: "rb2701".into(),
            direction: Direction::BUY,
            offset: Offset::OPEN,
            volume: 1,
            price_type: PriceType::LIMIT,
            limit_price: Some(3800.0),
            time_condition: TimeCondition::GFD,
            volume_condition: VolumeCondition::ANY,
            offset_leg2: None,
        }
        .to_value()
        .expect("value");
        assert_eq!(value["aid"], "insert_order");
        assert_eq!(value["direction"], "BUY");
        assert_eq!(value["price_type"], "LIMIT");
        assert_eq!(value["time_condition"], "GFD");
        assert!(value.get("offset_leg2").is_none());
    }
}
