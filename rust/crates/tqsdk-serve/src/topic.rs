use std::cmp::Ordering;
use std::fmt;

/// Typed websocket topic. Unknown topics are preserved so subscription echo
/// remains wire-compatible, but known topics are no longer string-compared.
#[derive(Debug, Clone, PartialEq, Eq, Hash)]
pub enum WsTopic {
    Account,
    Orders,
    Trades,
    Positions,
    Other(String),
}

impl WsTopic {
    pub fn as_str(&self) -> &str {
        match self {
            Self::Account => "account",
            Self::Orders => "orders",
            Self::Trades => "trades",
            Self::Positions => "positions",
            Self::Other(value) => value,
        }
    }
}

impl From<&str> for WsTopic {
    fn from(value: &str) -> Self {
        match value {
            "account" => Self::Account,
            "orders" => Self::Orders,
            "trades" => Self::Trades,
            "positions" => Self::Positions,
            other => Self::Other(other.to_string()),
        }
    }
}

impl Ord for WsTopic {
    fn cmp(&self, other: &Self) -> Ordering {
        self.as_str().cmp(other.as_str())
    }
}

impl PartialOrd for WsTopic {
    fn partial_cmp(&self, other: &Self) -> Option<Ordering> {
        Some(self.cmp(other))
    }
}

impl fmt::Display for WsTopic {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.write_str(self.as_str())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn known_topics_are_typed_and_unknown_is_preserved() {
        assert_eq!(WsTopic::from("account"), WsTopic::Account);
        assert_eq!(WsTopic::from("orders"), WsTopic::Orders);
        assert_eq!(WsTopic::from("custom").as_str(), "custom");
    }
}
