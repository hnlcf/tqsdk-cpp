use std::collections::VecDeque;
use std::sync::Arc;
use std::time::{SystemTime, UNIX_EPOCH};

use serde_json::{Value, json};
use tokio::sync::{broadcast, mpsc, oneshot};
use tqsdk_domain::{MarketDataPatch, TradePatch};
use tqsdk_ipc::ResumeAckBody;

const REPLAY_FRAMES: usize = 4096;

#[derive(Debug, Clone)]
pub struct ReplayTradeFrame {
    pub body: Arc<Value>,
    pub snapshot: bool,
}

#[derive(Debug, Clone)]
pub struct ResumePlan {
    pub ack: ResumeAckBody,
    pub md_frames: Vec<Arc<Value>>,
    pub td_frames: Vec<ReplayTradeFrame>,
}

#[derive(Debug, Clone)]
pub enum HubEvent {
    Market(Arc<Value>),
    Trade(Arc<Value>),
    TradeSnapshot(Arc<Value>),
}

#[derive(Clone)]
pub struct HubHandle {
    tx: mpsc::Sender<HubCommand>,
    events: broadcast::Sender<Arc<HubEvent>>,
}

enum HubCommand {
    PublishMarket(Value),
    PublishTrade(Value),
    PublishTradeSnapshot {
        data: Value,
        ready: bool,
    },
    PublishTradeStatus {
        status: String,
    },
    Resume {
        epoch: String,
        md_next_seq: u64,
        td_next_seq: u64,
        reply: oneshot::Sender<ResumePlan>,
    },
}

#[derive(Clone)]
struct TradeHistoryEntry {
    seq: u64,
    body: Arc<Value>,
    snapshot: bool,
}

struct Hub {
    epoch: String,
    md_seq: u64,
    td_seq: u64,
    md_history: VecDeque<(u64, Arc<Value>)>,
    td_history: VecDeque<TradeHistoryEntry>,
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

    /// Publish a full trade snapshot as a first-class, sequenced hub event.
    pub async fn publish_trade_snapshot(&self, data: Value, ready: bool) {
        let _ = self
            .tx
            .send(HubCommand::PublishTradeSnapshot { data, ready })
            .await;
    }

    /// Publish a status-only trade snapshot (no state reset on the node).
    pub async fn publish_trade_status(&self, status: &str) {
        let _ = self
            .tx
            .send(HubCommand::PublishTradeStatus {
                status: status.to_string(),
            })
            .await;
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
            return unavailable_plan();
        }
        rx.await.unwrap_or_else(|_| unavailable_plan())
    }
}

fn unavailable_plan() -> ResumePlan {
    ResumePlan {
        ack: ResumeAckBody {
            epoch: String::new(),
            md_replay: false,
            td_replay: false,
            md_from_seq: 0,
            td_from_seq: 0,
            td_snapshot_required: false,
            md_reset_required: false,
            error: "gateway hub unavailable".to_string(),
        },
        md_frames: Vec::new(),
        td_frames: Vec::new(),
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
                let body = Arc::new(json!({
                    "kind": "Diff",
                    "meta": {"epoch": hub.epoch, "seq": hub.md_seq},
                    "data": data,
                }));
                push_md_history(&mut hub.md_history, hub.md_seq, body.clone());
                let _ = hub.events.send(Arc::new(HubEvent::Market(body)));
            }
            HubCommand::PublishTrade(data) => {
                hub.td_seq = hub.td_seq.saturating_add(1);
                let body = Arc::new(json!({
                    "kind": "Diff",
                    "meta": {"epoch": hub.epoch, "seq": hub.td_seq},
                    "data": data,
                }));
                push_td_history(&mut hub.td_history, hub.td_seq, body.clone(), false);
                let _ = hub.events.send(Arc::new(HubEvent::Trade(body)));
            }
            HubCommand::PublishTradeSnapshot { data, ready } => {
                hub.td_seq = hub.td_seq.saturating_add(1);
                let body = Arc::new(json!({
                    "kind": "Snapshot",
                    "meta": {"epoch": hub.epoch, "seq": hub.td_seq},
                    "ready": ready,
                    "data": data,
                }));
                push_td_history(&mut hub.td_history, hub.td_seq, body.clone(), true);
                let _ = hub.events.send(Arc::new(HubEvent::TradeSnapshot(body)));
            }
            HubCommand::PublishTradeStatus { status } => {
                hub.td_seq = hub.td_seq.saturating_add(1);
                let body = Arc::new(json!({
                    "kind": "Snapshot",
                    "meta": {"epoch": hub.epoch, "seq": hub.td_seq},
                    "ready": false,
                    "status": status,
                    "data": {},
                }));
                push_td_history(&mut hub.td_history, hub.td_seq, body.clone(), true);
                let _ = hub.events.send(Arc::new(HubEvent::TradeSnapshot(body)));
            }
            HubCommand::Resume {
                epoch,
                md_next_seq,
                td_next_seq,
                reply,
            } => {
                let same_epoch = !epoch.is_empty() && epoch == hub.epoch;
                let (md_frames, md_incomplete) = if same_epoch {
                    replay_md(&hub.md_history, md_next_seq)
                } else {
                    (Vec::new(), false)
                };
                let (td_frames, td_incomplete) = if same_epoch {
                    replay_td(&hub.td_history, td_next_seq)
                } else {
                    (Vec::new(), false)
                };
                let md_replay = same_epoch && !md_frames.is_empty() && !md_incomplete;
                let td_replay = same_epoch && !td_frames.is_empty() && !td_incomplete;
                let mut errors = Vec::new();
                if !same_epoch {
                    errors.push("epoch changed".to_string());
                }
                if md_incomplete {
                    errors.push("md replay incomplete".to_string());
                }
                if td_incomplete {
                    errors.push("td replay incomplete".to_string());
                }
                let ack = ResumeAckBody {
                    epoch: hub.epoch.clone(),
                    md_replay,
                    td_replay,
                    md_from_seq: md_frames
                        .first()
                        .and_then(|frame| frame["meta"]["seq"].as_u64())
                        .unwrap_or(0),
                    td_from_seq: td_frames
                        .first()
                        .and_then(|frame| frame.body["meta"]["seq"].as_u64())
                        .unwrap_or(0),
                    td_snapshot_required: !same_epoch || td_next_seq <= 1 || td_incomplete,
                    md_reset_required: md_incomplete,
                    error: errors.join("; "),
                };
                let _ = reply.send(ResumePlan {
                    ack,
                    md_frames,
                    td_frames,
                });
            }
        }
    }
}

fn push_md_history(history: &mut VecDeque<(u64, Arc<Value>)>, seq: u64, body: Arc<Value>) {
    history.push_back((seq, body));
    while history.len() > REPLAY_FRAMES {
        history.pop_front();
    }
}

fn push_td_history(
    history: &mut VecDeque<TradeHistoryEntry>,
    seq: u64,
    body: Arc<Value>,
    snapshot: bool,
) {
    history.push_back(TradeHistoryEntry {
        seq,
        body,
        snapshot,
    });
    while history.len() > REPLAY_FRAMES {
        history.pop_front();
    }
}

/// Replay frames with `seq >= next_seq`, reporting whether the retained history
/// no longer covers the requested cursor.
fn replay_md(history: &VecDeque<(u64, Arc<Value>)>, next_seq: u64) -> (Vec<Arc<Value>>, bool) {
    if next_seq == 0 {
        return (Vec::new(), false);
    }
    let Some(oldest) = history.front().map(|(seq, _)| *seq) else {
        return (Vec::new(), false);
    };
    if next_seq < oldest {
        return (Vec::new(), true);
    }
    let frames = history
        .iter()
        .filter(|(seq, _)| *seq >= next_seq)
        .map(|(_, body)| body.clone())
        .collect();
    (frames, false)
}

fn replay_td(
    history: &VecDeque<TradeHistoryEntry>,
    next_seq: u64,
) -> (Vec<ReplayTradeFrame>, bool) {
    if next_seq == 0 {
        return (Vec::new(), false);
    }
    let Some(oldest) = history.front().map(|entry| entry.seq) else {
        return (Vec::new(), false);
    };
    if next_seq < oldest {
        return (Vec::new(), true);
    }
    let frames = history
        .iter()
        .filter(|entry| entry.seq >= next_seq)
        .map(|entry| ReplayTradeFrame {
            body: entry.body.clone(),
            snapshot: entry.snapshot,
        })
        .collect();
    (frames, false)
}
