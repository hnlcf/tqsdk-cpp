//! TQ wire normalization shared by market-data and archive collectors.

use serde_json::{Map, Value};

/// Drop order-book levels deeper than five levels, matching the public quote
/// schema contract.
pub fn drop_level(key: &str) -> bool {
    for prefix in ["bid_price", "ask_price", "bid_volume", "ask_volume"] {
        if let Some(level) = key.strip_prefix(prefix)
            && level.parse::<u32>().is_ok_and(|level| level > 5)
        {
            return true;
        }
    }
    false
}

/// Normalize a TQ quote patch into the public field names.
pub fn normalize_quote_patch(fields: &Map<String, Value>) -> Map<String, Value> {
    let mut out = Map::new();
    for (key, value) in fields {
        if drop_level(key) {
            continue;
        }
        if key == "amount" {
            out.insert("turnover".to_string(), value.clone());
        } else {
            out.insert(key.clone(), value.clone());
        }
    }
    out
}

/// Extract the exchange from a full TQ symbol.
///
/// Handles both `SHFE.rb2701` and continuous/derived symbols such as
/// `KQ.i@CFFEX.IH`.
pub fn exchange_from_symbol(symbol: &str) -> &str {
    if let Some((_, rest)) = symbol.rsplit_once('@')
        && let Some((exchange, _)) = rest.split_once('.')
        && !exchange.is_empty()
    {
        return exchange;
    }
    symbol
        .split_once('.')
        .map(|(exchange, _)| exchange)
        .filter(|exchange| !exchange.is_empty())
        .unwrap_or("UNKNOWN")
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn drops_levels_above_five() {
        assert!(drop_level("bid_price6"));
        assert!(drop_level("ask_volume9"));
        assert!(!drop_level("bid_price5"));
        assert!(!drop_level("last_price"));
    }

    #[test]
    fn renames_amount_to_turnover() {
        let fields = json!({
            "amount": 123.0,
            "last_price": 10.0,
            "bid_price6": 1.0
        });
        let out = normalize_quote_patch(fields.as_object().expect("object"));
        assert_eq!(out["turnover"], 123.0);
        assert!(out.get("amount").is_none());
        assert!(out.get("bid_price6").is_none());
    }

    #[test]
    fn extracts_exchange_from_plain_and_continuous_symbols() {
        assert_eq!(exchange_from_symbol("SHFE.rb2701"), "SHFE");
        assert_eq!(exchange_from_symbol("KQ.i@CFFEX.IH"), "CFFEX");
        assert_eq!(exchange_from_symbol("CFFEX.IH2701"), "CFFEX");
        assert_eq!(exchange_from_symbol("rb2701"), "UNKNOWN");
    }
}
