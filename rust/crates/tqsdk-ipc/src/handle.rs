use std::time::Duration;

use tokio::sync::{mpsc, oneshot};

use crate::error::{IpcError, Result};
use crate::protocol::{
    CommandAckBody, CommandBody, ServiceRequest, ServiceResponse, SubscribeBody,
};

const COMMAND_TIMEOUT: Duration = Duration::from_secs(10);
const SERVICE_TIMEOUT: Duration = Duration::from_secs(10);
const COMMAND_ATTEMPTS: usize = 2;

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
        for attempt in 0..COMMAND_ATTEMPTS {
            let (reply, response) = oneshot::channel();
            self.tx
                .send(IpcOutbound::Command {
                    body: body.clone(),
                    reply,
                })
                .map_err(|_| IpcError::Closed("ipc runtime is not running".to_string()))?;
            match tokio::time::timeout(COMMAND_TIMEOUT, response).await {
                Ok(Ok(result)) => return result,
                Ok(Err(_)) => {
                    return Err(IpcError::Closed("ipc connection closed".to_string()));
                }
                Err(_) if attempt + 1 < COMMAND_ATTEMPTS => {
                    tracing::warn!(rid = body.rid(), "IPC command ack timeout; retrying");
                }
                Err(_) => {
                    return Err(IpcError::Protocol(format!(
                        "command ack timeout for rid '{}'",
                        body.rid()
                    )));
                }
            }
        }
        Err(IpcError::Protocol("command retry exhausted".to_string()))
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
