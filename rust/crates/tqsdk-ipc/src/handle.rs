use std::time::Duration;

use tokio::sync::{mpsc, oneshot};

use crate::error::{IpcError, Result};
use crate::protocol::{
    CommandAckBody, CommandBody, ServiceRequest, ServiceResponse, SubscribeBody,
};

/// Command timeout is intentionally longer than the gateway CTP bridge ack
/// timeout so the gateway can return the real acknowledgement instead of the
/// node timing out and replaying the same request.
const COMMAND_TIMEOUT: Duration = Duration::from_secs(20);
/// Service calls may wait on CTP query RPCs (bounded to 20s in the gateway).
const SERVICE_TIMEOUT: Duration = Duration::from_secs(25);

pub enum IpcOutbound {
    Subscribe(SubscribeBody),
    Command {
        body: CommandBody,
        reply: oneshot::Sender<Result<CommandAckBody>>,
    },
    Service {
        body: ServiceRequest,
        reply: oneshot::Sender<Result<ServiceResponse>>,
    },
}

#[derive(Clone)]
pub struct IpcHandle {
    tx: mpsc::UnboundedSender<IpcOutbound>,
}

pub fn channel() -> (IpcHandle, mpsc::UnboundedReceiver<IpcOutbound>) {
    let (tx, rx) = mpsc::unbounded_channel();
    (IpcHandle { tx }, rx)
}

impl IpcHandle {
    pub fn subscribe(&self, body: SubscribeBody) -> Result<()> {
        tracing::debug!(
            symbols = body.symbols.len(),
            klines = body.klines.len(),
            release = body.release,
            "queue IPC subscribe"
        );
        self.tx
            .send(IpcOutbound::Subscribe(body))
            .map_err(|_| IpcError::Closed("ipc runtime is not running".to_string()))
    }

    pub async fn command(&self, body: CommandBody) -> Result<CommandAckBody> {
        let rid = body.rid().to_string();
        let (reply, response) = oneshot::channel();
        self.tx
            .send(IpcOutbound::Command { body, reply })
            .map_err(|_| IpcError::Closed("ipc runtime is not running".to_string()))?;
        match tokio::time::timeout(COMMAND_TIMEOUT, response).await {
            Ok(Ok(result)) => result,
            Ok(Err(_)) => Err(IpcError::Closed("ipc connection closed".to_string())),
            Err(_) => Err(IpcError::Protocol(format!(
                "command ack timeout for rid '{rid}'"
            ))),
        }
    }

    pub async fn service(&self, body: ServiceRequest) -> Result<ServiceResponse> {
        let rid = body.rid;
        let (reply, response) = oneshot::channel();
        self.tx
            .send(IpcOutbound::Service { body, reply })
            .map_err(|_| IpcError::Closed("ipc runtime is not running".to_string()))?;
        match tokio::time::timeout(SERVICE_TIMEOUT, response).await {
            Ok(Ok(result)) => result,
            Ok(Err(_)) => Err(IpcError::Closed("ipc connection closed".to_string())),
            Err(_) => Err(IpcError::Protocol(format!(
                "service response timeout for rid {rid}"
            ))),
        }
    }
}
