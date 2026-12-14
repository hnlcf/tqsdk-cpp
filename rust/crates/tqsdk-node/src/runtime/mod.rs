//! Node IPC runtime: connection state machine, desired subscription
//! reconciliation and stream sequence tracking.

mod connection;
mod desired;
mod pending;
mod split;
mod tracker;

pub(crate) use desired::DesiredSubscriptions;
pub use split::{MdRuntimeState, MdRuntimeStatus, run_md_ipc, run_td_ipc};

use std::time::Duration;

use tokio::sync::mpsc::UnboundedReceiver;
use tqsdk_ipc::{IpcError, IpcOutbound};
use tqsdk_serve::{ActorHandle, StatusUpdate};

use crate::config::IpcRuntimeConfig;
use tracker::StreamTracker;

const INITIAL_BACKOFF: Duration = Duration::from_millis(200);
const MAX_BACKOFF: Duration = Duration::from_secs(5);

pub async fn run_ipc(
    config: IpcRuntimeConfig,
    actor: ActorHandle,
    mut outbound: UnboundedReceiver<IpcOutbound>,
) {
    let mut desired = DesiredSubscriptions::default();
    // Preload subscriptions survive a gateway restart even if the actor's
    // initial outbound message was drained before the first connection.
    for symbol in &actor.settings().symbols {
        desired.apply(tqsdk_ipc::SubscribeBody {
            symbols: vec![symbol.clone()],
            klines: Vec::new(),
            release: false,
        });
    }
    let mut md_tracker = StreamTracker::default();
    let mut td_tracker = StreamTracker::default();
    let mut backoff = INITIAL_BACKOFF;
    tracing::info!(
        name = %config.name,
        transport = ?config.transport,
        encoding = ?config.encoding,
        tls = config.tls.is_some(),
        "IPC runtime starting"
    );

    loop {
        while let Ok(item) = outbound.try_recv() {
            match item {
                IpcOutbound::Subscribe(body) => desired.apply(body),
                IpcOutbound::Command { reply, .. } => {
                    let _ = reply.send(Err(IpcError::Closed("ipc disconnected".to_string())));
                }
                IpcOutbound::Service { reply, .. } => {
                    let _ = reply.send(Err(IpcError::Closed("ipc disconnected".to_string())));
                }
            }
        }
        let outcome = connection::run_connection(
            &config,
            &actor,
            &mut outbound,
            &mut desired,
            &mut md_tracker,
            &mut td_tracker,
        )
        .await;
        let reason = outcome
            .error
            .clone()
            .unwrap_or_else(|| "ipc disconnected".to_string());
        if outcome.error.is_some() {
            tracing::warn!(%reason, "IPC connection ended");
        } else {
            tracing::info!("IPC connection closed");
        }
        actor
            .status(StatusUpdate::Disconnected {
                error: reason.clone(),
            })
            .await
            .ok();
        if outcome.established {
            backoff = INITIAL_BACKOFF;
        } else {
            backoff = (backoff * 2).min(MAX_BACKOFF);
        }
        tokio::time::sleep(backoff).await;
    }
}
