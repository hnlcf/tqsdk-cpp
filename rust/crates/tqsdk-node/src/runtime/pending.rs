use std::collections::BTreeMap;

use tokio::sync::oneshot;
use tqsdk_ipc::{CommandAckBody, IpcError, ServiceResponse};

#[derive(Default)]
pub(crate) struct PendingReplies {
    pub(crate) commands: BTreeMap<String, oneshot::Sender<Result<CommandAckBody, IpcError>>>,
    pub(crate) services: BTreeMap<u64, oneshot::Sender<Result<ServiceResponse, IpcError>>>,
}

impl PendingReplies {
    pub(crate) fn fail_all(&mut self, reason: &str) {
        for (_, reply) in std::mem::take(&mut self.commands) {
            let _ = reply.send(Err(IpcError::Closed(reason.to_string())));
        }
        for (_, reply) in std::mem::take(&mut self.services) {
            let _ = reply.send(Err(IpcError::Closed(reason.to_string())));
        }
    }
}
