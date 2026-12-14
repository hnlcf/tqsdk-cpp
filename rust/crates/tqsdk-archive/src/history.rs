//! Archive history client now lives in `tqsdk-tq` so gateway and archive use
//! the same timeout and completion semantics.

pub use tqsdk_tq::history::{HistoryClient, HistoryOptions, fetch_page};
