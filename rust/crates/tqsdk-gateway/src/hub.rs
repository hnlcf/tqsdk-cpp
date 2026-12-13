use std::collections::VecDeque;
use std::sync::Arc;
use std::time::{SystemTime, UNIX_EPOCH};

use serde_json::{Value, json};
use tokio::sync::{broadcast, mpsc, oneshot};
use tqsdk_domain::{MarketDataPatch, TradePatch};
use tqsdk_ipc::ResumeAckBody;

const REPLAY_FRAMES: usize = 4096;

#[derive(Debug, Clone)]
pub struct ResumePlan {
    pub ack: ResumeAckBody,
    pub md_frames: Vec<Value>,
    pub td_frames: Vec<Value>,
}

#[derive(Debug, Clone)]
pub enum HubEvent {
    Market(Arc<Value>),
    Trade(Arc<Value>),
}

#[derive(Clone)]
pub struct HubHandle {
    tx: mpsc::Sender<HubCommand>,
    events: broadcast::Sender<Arc<HubEvent>>,
}

enum HubCommand {
    PublishMarket(Value),
    PublishTrade(Value),
    Resume {
        epoch: String,
        md_next_seq: u64,
        td_next_seq: u64,
        reply: oneshot::Sender<ResumePlan>,
    },
    SnapshotSeq {
        reply: oneshot::Sender<(String, u64)>,
    },
}

struct Hub {
    epoch: String,
    md_seq: u64,
    td_seq: u64,
    md_history: VecDeque<(u64, Value)>,
    td_history: VecDeque<(u64, Value)>,
    events: broadcast::Sender<Arc<HubEvent>>,
}

impl HubHandle {
    pub fn spawn() -> Self {
        let (tx, rx) = mpsc::channel(4096);
        let (events, _) = broadcast::channel(1024);
        let handle = Self {
            tx,
            events: events.clone(),
        };
        tokio::spawn(run_hub(rx, events));
        handle
    }

    pub fn subscribe(&self) -> broadcast::Receiver<Arc<HubEvent>> {
        self.events.subscribe()
    }

    pub async fn publish_market(&self, data: Value) {
        let _ = self.tx.send(HubCommand::PublishMarket(data)).await;
    }

    pub async fn publish_market_patch(&self, patch: &MarketDataPatch) {
        self.publish_market(patch.to_value()).await;
    }

    pub async fn publish_trade(&self, data: Value) {
        let _ = self.tx.send(HubCommand::PublishTrade(data)).await;
    }

    pub async fn publish_trade_patch(&self, patch: &TradePatch) {
        self.publish_trade(patch.to_value()).await;
    }

    pub async fn resume(&self, epoch: String, md_next_seq: u64, td_next_seq: u64) -> ResumePlan {
        let (reply, rx) = oneshot::channel();
        if self
            .tx
            .send(HubCommand::Resume {
                epoch,
                md_next_seq,
                td_next_seq,
                reply,
            })
            .await
            .is_err()
        {
            return ResumePlan {
                ack: ResumeAckBody {
                    epoch: String::new(),
                    md_replay: false,
                    td_replay: false,
                    md_from_seq: 0,
                    td_from_seq: 0,
                    td_snapshot_required: false,
                    error: "gateway hub unavailable".to_string(),
                },
                md_frames: Vec::new(),
                td_frames: Vec::new(),
            };
        }
        rx.await.unwrap_or_else(|_| ResumePlan {
            ack: ResumeAckBody {
                epoch: String::new(),
                md_replay: false,
                td_replay: false,
                md_from_seq: 0,
                td_from_seq: 0,
                td_snapshot_required: false,
                error: "gateway hub unavailable".to_string(),
            },
            md_frames: Vec::new(),
            td_frames: Vec::new(),
        })
    }

    pub async fn snapshot_seq(&self) -> (String, u64) {
        let (reply, rx) = oneshot::channel();
        if self
            .tx
            .send(HubCommand::SnapshotSeq { reply })
            .await
            .is_err()
        {
            return (String::new(), 0);
        }
        rx.await.unwrap_or((String::new(), 0))
    }
}

async fn run_hub(mut rx: mpsc::Receiver<HubCommand>, events: broadcast::Sender<Arc<HubEvent>>) {
    let nonce = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_nanos())
        .unwrap_or(0);
    let mut hub = Hub {
        epoch: format!("gw-rust-{nonce}"),
        md_seq: 0,
        td_seq: 0,
        md_history: VecDeque::new(),
        td_history: VecDeque::new(),
        events,
    };
    while let Some(command) = rx.recv().await {
        match command {
            HubCommand::PublishMarket(data) => {
                hub.md_seq = hub.md_seq.saturating_add(1);
                let body = json!({
                    "kind": "Diff",
                    "meta": {"epoch": hub.epoch, "seq": hub.md_seq},
                    "data": data,
                });
                push_history(&mut hub.md_history, hub.md_seq, &body);
                let _ = hub.events.send(Arc::new(HubEvent::Market(Arc::new(body))));
            }
            HubCommand::PublishTrade(data) => {
                hub.td_seq = hub.td_seq.saturating_add(1);
                let body = json!({
                    "kind": "Diff",
                    "meta": {"epoch": hub.epoch, "seq": hub.td_seq},
                    "data": data,
                });
                push_history(&mut hub.td_history, hub.td_seq, &body);
                let _ = hub.events.send(Arc::new(HubEvent::Trade(Arc::new(body))));
            }
            HubCommand::Resume {
                epoch,
                md_next_seq,
                td_next_seq,
                reply,
            } => {
                let same_epoch = !epoch.is_empty() && epoch == hub.epoch;
                let md_frames = if same_epoch {
                    replay(&hub.md_history, md_next_seq)
                } else {
                    Vec::new()
                };
                let td_frames = if same_epoch {
                    replay(&hub.td_history, td_next_seq)
                } else {
                    Vec::new()
                };
                let ack = ResumeAckBody {
                    epoch: hub.epoch.clone(),
                    md_replay: same_epoch && !md_frames.is_empty(),
                    td_replay: same_epoch && !td_frames.is_empty(),
                    md_from_seq: md_frames
                        .first()
                        .and_then(|frame| frame["meta"]["seq"].as_u64())
                        .unwrap_or(0),
                    td_from_seq: td_frames
                        .first()
                        .and_then(|frame| frame["meta"]["seq"].as_u64())
                        .unwrap_or(0),
                    td_snapshot_required: !same_epoch || td_next_seq <= 1,
                    error: if same_epoch {
                        String::new()
                    } else {
                        "epoch changed".to_string()
                    },
                };
                let _ = reply.send(ResumePlan {
                    ack,
                    md_frames,
                    td_frames,
                });
            }
            HubCommand::SnapshotSeq { reply } => {
                hub.td_seq = hub.td_seq.saturating_add(1);
                let _ = reply.send((hub.epoch.clone(), hub.td_seq));
            }
        }
    }
}

fn push_history(history: &mut VecDeque<(u64, Value)>, seq: u64, body: &Value) {
    history.push_back((seq, body.clone()));
    while history.len() > REPLAY_FRAMES {
        history.pop_front();
    }
}

fn replay(history: &VecDeque<(u64, Value)>, next_seq: u64) -> Vec<Value> {
    history
        .iter()
        .filter(|(seq, _)| *seq >= next_seq)
        .map(|(_, body)| body.clone())
        .collect()
}
