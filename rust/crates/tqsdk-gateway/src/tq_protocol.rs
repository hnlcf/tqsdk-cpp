use serde::Deserialize;
use serde_json::Value;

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
