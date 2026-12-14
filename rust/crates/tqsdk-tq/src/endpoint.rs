//! Canonical TQ endpoint defaults shared by gateway, archive and tooling.

pub const DEFAULT_TQ_HOST: &str = "openmd.shinnytech.com";
pub const DEFAULT_TQ_PORT: &str = "443";
pub const DEFAULT_TQ_PATH: &str = "/t/md/front/mobile";
pub const DEFAULT_TQ_TD_URL: &str = "wss://openmd.shinnytech.com/t/md/front/mobile";

pub fn default_tq_host() -> String {
    DEFAULT_TQ_HOST.to_string()
}

pub fn default_tq_port() -> String {
    DEFAULT_TQ_PORT.to_string()
}

pub fn default_tq_path() -> String {
    DEFAULT_TQ_PATH.to_string()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn defaults_are_consistent() {
        assert_eq!(default_tq_host(), "openmd.shinnytech.com");
        assert_eq!(default_tq_port(), "443");
        assert_eq!(default_tq_path(), "/t/md/front/mobile");
        assert!(DEFAULT_TQ_TD_URL.starts_with("wss://openmd.shinnytech.com/"));
    }
}
