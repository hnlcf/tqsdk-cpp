//! Node IPC runtime: connection state machine, desired subscription
//! reconciliation and stream sequence tracking.

mod desired;
mod pending;
mod split;
mod tracker;

pub(crate) use desired::DesiredSubscriptions;
pub use split::{MdRuntimeState, MdRuntimeStatus, run_md_ipc, run_td_ipc};
