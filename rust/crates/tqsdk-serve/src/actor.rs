use std::collections::BTreeMap;
use std::fmt;
use std::sync::Arc;
use std::sync::atomic::{AtomicU64, AtomicUsize, Ordering};
use std::time::Instant;

use serde_json::{Map, Value, json};
use thiserror::Error;
use tokio::sync::{broadcast, mpsc, oneshot};
use tqsdk_domain::{
    Entity, MarketDataPatch, MarketDelta, MarketState, Quote, TradePatch, TradingState,
};
use tqsdk_ipc::{IpcHandle, KlineSub, SubscribeBody};

use crate::risk::{RiskManager, RiskOrder, RiskReservation, RiskRuleSpec};
use crate::topic::WsTopic;

tokio::task_local! {
    /// Account selected by the HTTP/WS routing middleware for this request.
    pub static CURRENT_ACCOUNT: String;
}

#[derive(Clone)]
pub struct ServeSettings {
    pub bind: String,
    pub port: u16,
    pub ws_path: String,
    pub heartbeat_interval_ms: i64,
    pub max_clients: usize,
    pub max_queue: usize,
    pub slow_consumer_close_after: usize,
    pub max_queue_bytes: usize,
    pub default_account: String,
    pub primary_account: String,
    pub node_name: String,
    pub symbols: Vec<String>,
    pub ws_binary: bool,
    pub auth_token: Option<String>,
    pub account_ids: Vec<String>,
    pub archive_url: String,
    pub archive_token: Option<String>,
    pub archive_tls: Option<tqsdk_ipc::TlsOptions>,
    /// Optional JSON file used to persist transfer idempotency records and
    /// daily limits across node restarts.
    pub transfer_store: Option<std::path::PathBuf>,
}

fn redacted_option(value: &Option<String>) -> Option<&'static str> {
    value
        .as_ref()
        .map(|text| if text.is_empty() { "" } else { "<redacted>" })
}

impl fmt::Debug for ServeSettings {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("ServeSettings")
            .field("bind", &self.bind)
            .field("port", &self.port)
            .field("ws_path", &self.ws_path)
            .field("heartbeat_interval_ms", &self.heartbeat_interval_ms)
            .field("max_clients", &self.max_clients)
            .field("max_queue", &self.max_queue)
            .field("slow_consumer_close_after", &self.slow_consumer_close_after)
            .field("max_queue_bytes", &self.max_queue_bytes)
            .field("default_account", &self.default_account)
            .field("primary_account", &self.primary_account)
            .field("node_name", &self.node_name)
            .field("symbols", &self.symbols)
            .field("ws_binary", &self.ws_binary)
            .field("auth_token", &redacted_option(&self.auth_token))
            .field("account_ids", &self.account_ids)
            .field("archive_url", &self.archive_url)
            .field("archive_token", &redacted_option(&self.archive_token))
            .field("archive_tls", &self.archive_tls.is_some())
            .field("transfer_store", &self.transfer_store)
            .finish()
    }
}

impl Default for ServeSettings {
    fn default() -> Self {
        Self {
            bind: "127.0.0.1".to_string(),
            port: 18082,
            ws_path: "/stream".to_string(),
            heartbeat_interval_ms: 30_000,
            max_clients: 256,
            max_queue: 1024,
            slow_consumer_close_after: 2048,
            max_queue_bytes: 16_777_216,
            default_account: "default".to_string(),
            primary_account: "default".to_string(),
            node_name: "rust-node".to_string(),
            symbols: Vec::new(),
            ws_binary: false,
            auth_token: None,
            account_ids: Vec::new(),
            archive_url: "http://127.0.0.1:18093".to_string(),
            archive_token: None,
            archive_tls: None,
            transfer_store: None,
        }
    }
}

#[derive(Debug, Default)]
pub struct WsMetrics {
    pub(crate) queued_bytes: AtomicUsize,
    pub(crate) queued_messages: AtomicUsize,
    pub(crate) peak_bytes: AtomicUsize,
    pub(crate) peak_messages: AtomicUsize,
}

impl WsMetrics {
    pub(crate) fn enqueue(&self, bytes: usize) {
        self.queued_bytes.fetch_add(bytes, Ordering::Relaxed);
        let messages = self.queued_messages.fetch_add(1, Ordering::Relaxed) + 1;
        let queued_bytes = self.queued_bytes.load(Ordering::Relaxed);
        self.peak_bytes.fetch_max(queued_bytes, Ordering::Relaxed);
        self.peak_messages.fetch_max(messages, Ordering::Relaxed);
    }

    pub(crate) fn dequeue(&self, bytes: usize) {
        self.queued_bytes.fetch_sub(bytes, Ordering::Relaxed);
        self.queued_messages.fetch_sub(1, Ordering::Relaxed);
    }
}

#[derive(Debug, Default)]
pub struct AuthMetrics {
    requests: AtomicU64,
    errors: AtomicU64,
}

impl AuthMetrics {
    pub(crate) fn record(&self, allowed: bool) {
        self.requests.fetch_add(1, Ordering::Relaxed);
        if !allowed {
            self.errors.fetch_add(1, Ordering::Relaxed);
        }
    }
}

#[derive(Debug, Clone)]
pub struct Status {
    pub started: bool,
    pub closed: bool,
    pub md_present: bool,
    pub md_ready: bool,
    pub md_connected: bool,
    pub td_present: bool,
    pub td_ready: bool,
    pub td_connected: bool,
    pub phase: String,
    pub expected_disconnect: bool,
    pub gateway_error: String,
    pub epoch: String,
    pub md_seq: u64,
    pub td_seq: u64,
}

impl Default for Status {
    fn default() -> Self {
        Self {
            started: true,
            closed: false,
            md_present: true,
            md_ready: false,
            md_connected: false,
            td_present: true,
            td_ready: false,
            td_connected: false,
            phase: "unknown".to_string(),
            expected_disconnect: false,
            gateway_error: String::new(),
            epoch: String::new(),
            md_seq: 0,
            td_seq: 0,
        }
    }
}

impl Status {
    pub fn ready(&self) -> bool {
        self.started && !self.closed && self.md_ready && self.td_ready
    }

    pub fn readiness_json(&self) -> Value {
        json!({
            "ready": self.ready(),
            "started": self.started,
            "closed": self.closed,
            "md": {
                "present": self.md_present,
                "ready": self.md_ready,
                "connected": self.md_connected,
            },
            "td": {
                "present": self.td_present,
                "ready": self.td_ready,
                "connected": self.td_connected,
                "phase": self.phase,
                "expected_disconnect": self.expected_disconnect,
            },
        })
    }
}

#[derive(Debug, Clone)]
pub enum StatusUpdate {
    Connecting,
    MarketFrame {
        seq: u64,
    },
    TradeFrame {
        seq: u64,
        ready: bool,
    },
    TradeState {
        seq: u64,
        ready: bool,
        phase: String,
        expected_disconnect: bool,
    },
    ResumeAck {
        epoch: String,
        md_from_seq: u64,
        td_from_seq: u64,
        td_snapshot_required: bool,
        error: String,
    },
    IpcStats {
        md_duplicates: u64,
        td_duplicates: u64,
        md_gaps: u64,
        td_gaps: u64,
        md_epoch_changes: u64,
        td_epoch_changes: u64,
    },
    MdConnecting,
    MdResumeAck {
        epoch: String,
        md_from_seq: u64,
        error: String,
    },
    MdDisconnected {
        error: String,
    },
    MdState {
        ready: bool,
        connected: bool,
        seq: u64,
        error: String,
    },
    MdStats {
        duplicates: u64,
        gaps: u64,
        epoch_changes: u64,
    },
    TdConnecting,
    TdResumeAck {
        epoch: String,
        td_from_seq: u64,
        td_snapshot_required: bool,
        error: String,
    },
    TdDisconnected {
        error: String,
    },
    TdStats {
        duplicates: u64,
        gaps: u64,
        epoch_changes: u64,
    },
    Disconnected {
        error: String,
    },
    Closed,
}

#[derive(Debug, Clone)]
pub enum ReadRequest {
    Status,
    Metrics,
    Quote(String),
    Quotes(Vec<String>),
    Ticks(String, usize),
    Kline {
        symbol: String,
        duration_ns: i64,
        width: usize,
        limit: usize,
    },
    Accounts,
    Account,
    Orders,
    Trades,
    Positions,
    TradingSnapshot,
    Portfolio,
    RiskStatus,
}

#[derive(Debug, Clone)]
pub struct SnapshotRequest {
    pub symbols: Vec<String>,
    pub klines: Vec<(String, i64)>,
    pub topics: Vec<WsTopic>,
}

#[derive(Debug, Clone, Default)]
pub struct TradingView {
    pub account: Entity,
    pub orders: BTreeMap<String, Entity>,
    pub positions: BTreeMap<String, Entity>,
    pub quotes: BTreeMap<String, Quote>,
}

#[derive(Debug)]
pub enum NodeEvent {
    Market(MarketDelta),
    Trading(Box<TradingState>),
}

#[derive(Debug, Error)]
pub enum ActorError {
    #[error("node actor is unavailable")]
    Unavailable,
}

type ReadReply = oneshot::Sender<Result<Value, ActorError>>;

enum Command {
    EnsureQuotes(Vec<String>),
    EnsureTicks(String),
    EnsureKline {
        symbol: String,
        duration_ns: i64,
        view_width: i32,
    },
    WsAdd {
        symbols: Vec<String>,
        klines: Vec<(String, i64, i32)>,
    },
    WsRemove {
        symbols: Vec<String>,
        klines: Vec<(String, i64)>,
    },
    Snapshot {
        request: SnapshotRequest,
        reply: oneshot::Sender<Value>,
    },
    Read {
        request: ReadRequest,
        reply: ReadReply,
    },
    TradingView {
        symbols: Vec<String>,
        reply: oneshot::Sender<Result<TradingView, ActorError>>,
    },
    RiskCheck {
        order: RiskOrder,
        reply: oneshot::Sender<Result<Option<String>, ActorError>>,
    },
    RiskOnInsert(RiskOrder),
    RiskReserve {
        order: RiskOrder,
        reply: oneshot::Sender<Result<Result<Option<RiskReservation>, String>, ActorError>>,
    },
    RiskCommit(RiskReservation),
    RiskRelease(RiskReservation),
    RiskAdd {
        spec: RiskRuleSpec,
        reply: oneshot::Sender<Result<Result<usize, String>, ActorError>>,
    },
    RiskClear {
        reply: oneshot::Sender<Result<usize, ActorError>>,
    },
    ApplyMarket(MarketDataPatch),
    ApplyTrade {
        data: TradePatch,
        reset: bool,
    },
    Status(StatusUpdate),
    SetAccountIds(Vec<String>),
    Shutdown,
    WsJoin {
        reply: oneshot::Sender<bool>,
    },
    WsLeave,
    WsDrop,
    WsSlowClose,
}

/// Subscription message emitted by an account actor when the node uses a
/// shared market-data connection for multiple accounts.
#[derive(Debug, Clone)]
pub struct AccountSubscription {
    pub account: String,
    pub body: SubscribeBody,
}

/// Message sent to a shared market-data runtime.
#[derive(Debug, Clone)]
pub enum MarketInbound {
    Subscribe(AccountSubscription),
    RemoveAccount { account: String },
}

/// Where an actor sends upstream market-data subscription changes.
#[derive(Clone)]
pub enum MarketChannel {
    /// Legacy combined gateway connection: subscriptions travel on the same
    /// IPC channel as commands/services.
    Ipc(IpcHandle),
    /// Shared market-data runtime: each actor tags its delta with its account
    /// id so the runtime can union/reconcile subscriptions globally.
    Shared(mpsc::UnboundedSender<MarketInbound>),
}

#[derive(Clone)]
pub struct ActorHandle {
    tx: mpsc::Sender<Command>,
    events: broadcast::Sender<Arc<NodeEvent>>,
    settings: Arc<std::sync::RwLock<Arc<ServeSettings>>>,
    ipc: Arc<std::sync::RwLock<IpcHandle>>,
    accounts: Arc<std::sync::RwLock<BTreeMap<String, ActorHandle>>>,
    ws_metrics: Arc<WsMetrics>,
    auth_metrics: Arc<AuthMetrics>,
}

impl ActorHandle {
    pub fn spawn(settings: ServeSettings, ipc: IpcHandle) -> Self {
        let market = MarketChannel::Ipc(ipc.clone());
        Self::spawn_with_market(settings, ipc, market)
    }

    /// Spawn an actor whose trading IPC and market-data subscription channel
    /// are separate. Used by the split shared-MD topology.
    pub fn spawn_split(
        settings: ServeSettings,
        td_ipc: IpcHandle,
        market_tx: mpsc::UnboundedSender<MarketInbound>,
    ) -> Self {
        Self::spawn_with_market(settings, td_ipc, MarketChannel::Shared(market_tx))
    }

    fn spawn_with_market(settings: ServeSettings, ipc: IpcHandle, market: MarketChannel) -> Self {
        let (tx, rx) = mpsc::channel(4096);
        let (events, _) = broadcast::channel(512);
        let settings = Arc::new(settings);
        let ws_metrics = Arc::new(WsMetrics::default());
        let auth_metrics = Arc::new(AuthMetrics::default());
        let handle = Self {
            tx,
            events: events.clone(),
            settings: Arc::new(std::sync::RwLock::new(settings.clone())),
            ipc: Arc::new(std::sync::RwLock::new(ipc)),
            accounts: Arc::new(std::sync::RwLock::new(BTreeMap::new())),
            ws_metrics: ws_metrics.clone(),
            auth_metrics: auth_metrics.clone(),
        };
        tokio::spawn(run_actor(
            rx,
            events,
            settings,
            market,
            ws_metrics,
            auth_metrics,
        ));
        handle
    }

    pub fn ws_metrics(&self) -> Arc<WsMetrics> {
        self.resolve().ws_metrics.clone()
    }

    pub fn record_auth(&self, allowed: bool) {
        self.resolve().auth_metrics.record(allowed);
    }

    pub fn accounts_registry(&self) -> Arc<std::sync::RwLock<BTreeMap<String, ActorHandle>>> {
        self.accounts.clone()
    }

    pub fn with_accounts(self, accounts: BTreeMap<String, ActorHandle>) -> Self {
        {
            let mut registry = self.accounts.write().unwrap_or_else(|e| e.into_inner());
            *registry = accounts;
        }
        self.sync_account_ids();
        self
    }

    pub fn register_account(&self, id: String, handle: ActorHandle) {
        {
            let mut registry = self.accounts.write().unwrap_or_else(|e| e.into_inner());
            registry.insert(id, handle);
        }
        self.sync_account_ids();
    }

    pub fn unregister_account(&self, id: &str) -> Option<ActorHandle> {
        let removed = {
            let mut registry = self.accounts.write().unwrap_or_else(|e| e.into_inner());
            registry.remove(id)
        };
        self.sync_account_ids();
        removed
    }

    /// Ask every actor to refresh its account id list (used by `/accounts`).
    pub fn sync_account_ids(&self) {
        let ids = self.account_ids();
        let handles = self.account_handles();
        if handles.is_empty() {
            let _ = self.tx.try_send(Command::SetAccountIds(ids));
            return;
        }
        for (_, handle) in handles {
            let _ = handle.tx.try_send(Command::SetAccountIds(ids.clone()));
        }
    }

    pub fn account_handles(&self) -> Vec<(String, ActorHandle)> {
        let registry = self.accounts.read().unwrap_or_else(|e| e.into_inner());
        if registry.is_empty() {
            return Vec::new();
        }
        registry
            .iter()
            .map(|(id, handle)| (id.clone(), handle.clone()))
            .collect()
    }

    pub fn account(&self, account: &str) -> ActorHandle {
        let registry = self.accounts.read().unwrap_or_else(|e| e.into_inner());
        registry
            .get(account)
            .cloned()
            .unwrap_or_else(|| self.clone())
    }

    pub fn account_ids(&self) -> Vec<String> {
        let registry = self.accounts.read().unwrap_or_else(|e| e.into_inner());
        if registry.is_empty() {
            vec![
                self.settings
                    .read()
                    .unwrap_or_else(|error| error.into_inner())
                    .primary_account
                    .clone(),
            ]
        } else {
            registry.keys().cloned().collect()
        }
    }

    pub fn has_account(&self, account: &str) -> bool {
        account.is_empty() || {
            let registry = self.accounts.read().unwrap_or_else(|e| e.into_inner());
            if registry.is_empty() {
                account
                    == self
                        .settings
                        .read()
                        .unwrap_or_else(|error| error.into_inner())
                        .primary_account
            } else {
                registry.contains_key(account)
            }
        }
    }

    fn resolve(&self) -> ActorHandle {
        let registry = self.accounts.read().unwrap_or_else(|e| e.into_inner());
        if registry.is_empty() {
            return self.clone();
        }
        CURRENT_ACCOUNT
            .try_with(|account| registry.get(account).cloned())
            .ok()
            .flatten()
            .unwrap_or_else(|| self.clone())
    }

    pub fn ipc(&self) -> IpcHandle {
        self.resolve()
            .ipc
            .read()
            .unwrap_or_else(|error| error.into_inner())
            .clone()
    }

    /// Swap the trading IPC sender after a dynamic gateway endpoint change.
    pub fn replace_ipc(&self, handle: IpcHandle) {
        let target = self.resolve();
        *target
            .ipc
            .write()
            .unwrap_or_else(|error| error.into_inner()) = handle;
    }

    pub fn settings(&self) -> Arc<ServeSettings> {
        self.resolve()
            .settings
            .read()
            .unwrap_or_else(|error| error.into_inner())
            .clone()
    }

    /// Update the default/primary account used for requests without an
    /// explicit `?account=` selector (used when dynamically removing the old
    /// primary account).
    pub fn update_route_defaults(&self, primary: &str) {
        let target = self.resolve();
        let mut guard = target
            .settings
            .write()
            .unwrap_or_else(|error| error.into_inner());
        let mut next = (**guard).clone();
        next.primary_account = primary.to_string();
        next.default_account = primary.to_string();
        *guard = Arc::new(next);
    }

    pub fn subscribe_events(&self) -> broadcast::Receiver<Arc<NodeEvent>> {
        self.resolve().events.subscribe()
    }

    async fn send(&self, command: Command) -> Result<(), ActorError> {
        self.resolve()
            .tx
            .send(command)
            .await
            .map_err(|_| ActorError::Unavailable)
    }

    pub async fn ensure_quotes(&self, symbols: Vec<String>) -> Result<(), ActorError> {
        self.send(Command::EnsureQuotes(symbols)).await
    }

    pub async fn ensure_ticks(&self, symbol: String) -> Result<(), ActorError> {
        self.send(Command::EnsureTicks(symbol)).await
    }

    pub async fn ensure_kline(
        &self,
        symbol: String,
        duration_ns: i64,
        view_width: i32,
    ) -> Result<(), ActorError> {
        self.send(Command::EnsureKline {
            symbol,
            duration_ns,
            view_width,
        })
        .await
    }

    pub async fn ws_add(
        &self,
        symbols: Vec<String>,
        klines: Vec<(String, i64, i32)>,
    ) -> Result<(), ActorError> {
        self.send(Command::WsAdd { symbols, klines }).await
    }

    pub async fn ws_remove(
        &self,
        symbols: Vec<String>,
        klines: Vec<(String, i64)>,
    ) -> Result<(), ActorError> {
        self.send(Command::WsRemove { symbols, klines }).await
    }

    async fn read_direct(&self, request: ReadRequest) -> Result<Value, ActorError> {
        let (reply, rx) = oneshot::channel();
        self.tx
            .send(Command::Read { request, reply })
            .await
            .map_err(|_| ActorError::Unavailable)?;
        rx.await.map_err(|_| ActorError::Unavailable)?
    }

    pub async fn read(&self, request: ReadRequest) -> Result<Value, ActorError> {
        let (reply, rx) = oneshot::channel();
        self.send(Command::Read { request, reply }).await?;
        rx.await.map_err(|_| ActorError::Unavailable)?
    }

    /// Aggregate the portfolio view across every configured account.
    pub async fn portfolio(&self) -> Result<Value, ActorError> {
        if self
            .accounts
            .read()
            .unwrap_or_else(|e| e.into_inner())
            .is_empty()
        {
            return self.read_direct(ReadRequest::Portfolio).await;
        }
        let mut accounts = Map::new();
        let mut positions = Vec::new();
        let mut totals = [
            ("balance", 0.0_f64),
            ("available", 0.0_f64),
            ("margin", 0.0_f64),
            ("float_profit", 0.0_f64),
            ("close_profit", 0.0_f64),
            ("commission", 0.0_f64),
        ];
        let primary = self
            .settings
            .read()
            .unwrap_or_else(|error| error.into_inner())
            .primary_account
            .clone();
        let handles = self.account_handles();
        for (id, handle) in handles.iter() {
            let value = handle.read_direct(ReadRequest::Portfolio).await?;
            if let Some(mut entry) = value
                .get("accounts")
                .and_then(Value::as_object)
                .and_then(|accounts| accounts.get(id))
                .cloned()
            {
                entry["primary"] = json!(id == &primary);
                entry["ready"] = value["accounts"][id]["ready"].clone();
                accounts.insert(id.clone(), entry);
            }
            if let Some(items) = value.get("positions").and_then(Value::as_array) {
                positions.extend(items.iter().cloned());
            }
            for (key, total) in &mut totals {
                *total += value
                    .get("totals")
                    .and_then(|totals| totals.get(*key))
                    .and_then(Value::as_f64)
                    .unwrap_or(0.0);
            }
        }
        let mut total_map = Map::new();
        for (key, value) in totals {
            total_map.insert(key.to_string(), json!(value));
        }
        Ok(json!({
            "default": primary,
            "accounts": accounts,
            "positions": positions,
            "totals": total_map,
        }))
    }

    pub async fn trading_view(&self, symbols: Vec<String>) -> Result<TradingView, ActorError> {
        let (reply, rx) = oneshot::channel();
        self.send(Command::TradingView { symbols, reply }).await?;
        rx.await.map_err(|_| ActorError::Unavailable)?
    }

    pub async fn risk_check(&self, order: RiskOrder) -> Result<Option<String>, ActorError> {
        let (reply, rx) = oneshot::channel();
        self.send(Command::RiskCheck { order, reply }).await?;
        rx.await.map_err(|_| ActorError::Unavailable)?
    }

    pub async fn risk_on_insert(&self, order: RiskOrder) -> Result<(), ActorError> {
        self.send(Command::RiskOnInsert(order)).await
    }

    pub async fn risk_reserve(
        &self,
        order: RiskOrder,
    ) -> Result<Result<Option<RiskReservation>, String>, ActorError> {
        let (reply, rx) = oneshot::channel();
        self.send(Command::RiskReserve { order, reply }).await?;
        rx.await.map_err(|_| ActorError::Unavailable)?
    }

    pub async fn risk_commit(&self, reservation: RiskReservation) -> Result<(), ActorError> {
        self.send(Command::RiskCommit(reservation)).await
    }

    pub async fn risk_release(&self, reservation: RiskReservation) -> Result<(), ActorError> {
        self.send(Command::RiskRelease(reservation)).await
    }

    pub async fn risk_add(&self, spec: RiskRuleSpec) -> Result<Result<usize, String>, ActorError> {
        let (reply, rx) = oneshot::channel();
        self.send(Command::RiskAdd { spec, reply }).await?;
        rx.await.map_err(|_| ActorError::Unavailable)?
    }

    pub async fn risk_clear(&self) -> Result<usize, ActorError> {
        let (reply, rx) = oneshot::channel();
        self.send(Command::RiskClear { reply }).await?;
        rx.await.map_err(|_| ActorError::Unavailable)?
    }

    pub async fn snapshot(&self, request: SnapshotRequest) -> Result<Value, ActorError> {
        let (reply, rx) = oneshot::channel();
        self.send(Command::Snapshot { request, reply }).await?;
        rx.await.map_err(|_| ActorError::Unavailable)
    }

    pub async fn apply_market(&self, patch: MarketDataPatch) -> Result<(), ActorError> {
        self.send(Command::ApplyMarket(patch)).await
    }

    pub async fn apply_trade(&self, patch: TradePatch, reset: bool) -> Result<(), ActorError> {
        self.send(Command::ApplyTrade { data: patch, reset }).await
    }

    pub async fn status(&self, update: StatusUpdate) -> Result<(), ActorError> {
        self.send(Command::Status(update)).await
    }

    /// Broadcast a status update (typically `Closed`) to every account actor.
    pub async fn shutdown_all(&self) {
        let handles = self.account_handles();
        if handles.is_empty() {
            let _ = self.tx.send(Command::Shutdown).await;
            return;
        }
        for (_, handle) in handles {
            let _ = handle.tx.send(Command::Shutdown).await;
        }
    }

    /// Stop one account actor after it has been detached from the router.
    pub async fn shutdown_account(&self) {
        let _ = self.tx.send(Command::Shutdown).await;
    }

    pub async fn ws_join(&self) -> Result<bool, ActorError> {
        let (reply, rx) = oneshot::channel();
        self.send(Command::WsJoin { reply }).await?;
        rx.await.map_err(|_| ActorError::Unavailable)
    }

    pub async fn ws_leave(&self) -> Result<(), ActorError> {
        self.send(Command::WsLeave).await
    }

    pub async fn ws_drop(&self) -> Result<(), ActorError> {
        self.send(Command::WsDrop).await
    }

    pub async fn ws_slow_close(&self) -> Result<(), ActorError> {
        self.send(Command::WsSlowClose).await
    }
}

type KlineAdd = (String, i64, i32);

#[derive(Debug, Default)]
struct KlineRef {
    refs: usize,
    width: i32,
}

#[derive(Default)]
struct SubscriptionBook {
    symbols: BTreeMap<String, usize>,
    klines: BTreeMap<(String, i64), KlineRef>,
}

impl SubscriptionBook {
    fn add_symbols(&mut self, symbols: &[String]) -> Vec<String> {
        let mut fresh = Vec::new();
        for symbol in symbols {
            if symbol.is_empty() {
                continue;
            }
            let count = self.symbols.entry(symbol.clone()).or_insert(0);
            if *count == 0 {
                fresh.push(symbol.clone());
            }
            *count += 1;
        }
        fresh
    }

    /// Ensure cache/read symbols are subscribed without growing the reference
    /// count on every HTTP read.
    fn ensure_symbols(&mut self, symbols: &[String]) -> Vec<String> {
        let mut fresh = Vec::new();
        for symbol in symbols {
            if symbol.is_empty() {
                continue;
            }
            if let std::collections::btree_map::Entry::Vacant(entry) =
                self.symbols.entry(symbol.clone())
            {
                entry.insert(1);
                fresh.push(symbol.clone());
            }
        }
        fresh
    }

    fn remove_symbols(&mut self, symbols: &[String]) -> Vec<String> {
        let mut released = Vec::new();
        for symbol in symbols {
            let release = if let Some(count) = self.symbols.get_mut(symbol) {
                *count = count.saturating_sub(1);
                *count == 0
            } else {
                false
            };
            if release {
                self.symbols.remove(symbol);
                released.push(symbol.clone());
            }
        }
        released
    }

    fn add_klines(&mut self, klines: &[(String, i64, i32)]) -> (Vec<KlineAdd>, Vec<KlineAdd>) {
        let mut fresh = Vec::new();
        let mut updated = Vec::new();
        for (symbol, duration, width) in klines {
            if symbol.is_empty() || *duration <= 0 {
                continue;
            }
            let width = (*width).max(200);
            let key = (symbol.clone(), *duration);
            match self.klines.get_mut(&key) {
                Some(existing) => {
                    existing.refs += 1;
                    if width > existing.width {
                        existing.width = width;
                        updated.push((symbol.clone(), *duration, width));
                    }
                }
                None => {
                    self.klines.insert(key, KlineRef { refs: 1, width });
                    fresh.push((symbol.clone(), *duration, width));
                }
            }
        }
        (fresh, updated)
    }

    fn ensure_klines(&mut self, klines: &[(String, i64, i32)]) -> Vec<(String, i64, i32)> {
        let mut fresh = Vec::new();
        for (symbol, duration, width) in klines {
            if symbol.is_empty() || *duration <= 0 {
                continue;
            }
            let width = (*width).max(200);
            let key = (symbol.clone(), *duration);
            match self.klines.get_mut(&key) {
                Some(existing) => {
                    if width > existing.width {
                        existing.width = width;
                        fresh.push((symbol.clone(), *duration, width));
                    }
                }
                None => {
                    self.klines.insert(key, KlineRef { refs: 1, width });
                    fresh.push((symbol.clone(), *duration, width));
                }
            }
        }
        fresh
    }

    fn remove_klines(&mut self, klines: &[(String, i64)]) -> Vec<(String, i64)> {
        let mut released = Vec::new();
        for key in klines {
            let release = if let Some(entry) = self.klines.get_mut(key) {
                entry.refs = entry.refs.saturating_sub(1);
                entry.refs == 0
            } else {
                false
            };
            if release {
                self.klines.remove(key);
                released.push(key.clone());
            }
        }
        released
    }
}

struct ActorState {
    market: MarketState,
    status: Status,
    subscriptions: SubscriptionBook,
    market_channel: MarketChannel,
    account_id: String,
    account_ids: Vec<String>,
    events: broadcast::Sender<Arc<NodeEvent>>,
    settings: Arc<ServeSettings>,
    started_at: Instant,
    ws_clients: usize,
    ws_dropped: u64,
    ws_slow_closed: u64,
    md_frames: u64,
    td_frames: u64,
    md_resume_requests: u64,
    td_resume_requests: u64,
    md_duplicates: u64,
    td_duplicates: u64,
    md_gaps: u64,
    td_gaps: u64,
    md_epoch_changes: u64,
    td_epoch_changes: u64,
    risk: RiskManager,
    ws_metrics: Arc<WsMetrics>,
    auth_metrics: Arc<AuthMetrics>,
}

impl ActorState {
    fn send_subscribe(&self, symbols: Vec<String>, klines: Vec<(String, i64, i32)>, release: bool) {
        if symbols.is_empty() && klines.is_empty() {
            return;
        }
        let body = SubscribeBody {
            symbols,
            klines: klines
                .into_iter()
                .map(|(symbol, duration_ns, view_width)| KlineSub {
                    symbol,
                    duration_ns,
                    view_width: view_width.max(200),
                })
                .collect(),
            release,
        };
        tracing::debug!(
            symbols = body.symbols.len(),
            klines = body.klines.len(),
            release = body.release,
            "actor sending IPC subscription"
        );
        match &self.market_channel {
            MarketChannel::Ipc(ipc) => {
                let _ = ipc.subscribe(body);
            }
            MarketChannel::Shared(tx) => {
                let _ = tx.send(MarketInbound::Subscribe(AccountSubscription {
                    account: self.account_id.clone(),
                    body,
                }));
            }
        }
    }

    fn ensure_quote(&mut self, symbol: &str) {
        self.market.ensure_quote(symbol);
        let fresh = self.subscriptions.ensure_symbols(&[symbol.to_string()]);
        self.send_subscribe(fresh, Vec::new(), false);
    }

    fn ensure_quotes(&mut self, symbols: &[String]) {
        for symbol in symbols {
            self.market.ensure_quote(symbol);
        }
        let fresh = self.subscriptions.ensure_symbols(symbols);
        self.send_subscribe(fresh, Vec::new(), false);
    }

    fn ensure_ticks(&mut self, symbol: &str) {
        self.market.ensure_tick_series(symbol, 200);
        self.ensure_quote(symbol);
    }

    fn ensure_kline(&mut self, symbol: &str, duration_ns: i64, view_width: i32) {
        self.market.ensure_kline(symbol, duration_ns);
        let fresh =
            self.subscriptions
                .ensure_klines(&[(symbol.to_string(), duration_ns, view_width)]);
        self.send_subscribe(Vec::new(), fresh, false);
    }

    fn ws_add(&mut self, symbols: &[String], klines: &[(String, i64, i32)]) {
        for symbol in symbols {
            self.market.ensure_quote(symbol);
        }
        for (symbol, duration_ns, _) in klines {
            self.market.ensure_kline(symbol, *duration_ns);
        }
        let fresh_symbols = self.subscriptions.add_symbols(symbols);
        let (fresh_klines, updated_klines) = self.subscriptions.add_klines(klines);
        self.send_subscribe(fresh_symbols, fresh_klines, false);
        if !updated_klines.is_empty() {
            // A wider view_width must refresh the upstream chart while keeping
            // gateway/MD reference counts balanced: release then re-add.
            let release: Vec<(String, i64)> = updated_klines
                .iter()
                .map(|(symbol, duration, _)| (symbol.clone(), *duration))
                .collect();
            self.send_subscribe(
                Vec::new(),
                release
                    .into_iter()
                    .map(|(symbol, duration)| (symbol, duration, 200))
                    .collect(),
                true,
            );
            self.send_subscribe(Vec::new(), updated_klines, false);
        }
    }

    fn ws_remove(&mut self, symbols: &[String], klines: &[(String, i64)]) {
        let released_symbols = self.subscriptions.remove_symbols(symbols);
        let released_klines = self.subscriptions.remove_klines(klines);
        self.send_subscribe(
            released_symbols,
            released_klines
                .into_iter()
                .map(|(symbol, duration)| (symbol, duration, 200))
                .collect(),
            true,
        );
    }

    fn snapshot(&self, request: &SnapshotRequest) -> Value {
        let mut snapshot = Map::new();
        let mut quotes = Map::new();
        for symbol in &request.symbols {
            if let Some(quote) = self.market.quote_json(symbol) {
                quotes.insert(symbol.clone(), quote);
            }
        }
        if !quotes.is_empty() {
            snapshot.insert("quotes".to_string(), Value::Object(quotes));
        }
        let mut klines = Map::new();
        for (symbol, duration_ns) in &request.klines {
            if let Some(stream) = self.market.klines.get(&(symbol.clone(), *duration_ns)) {
                let per_symbol = klines
                    .entry(symbol.clone())
                    .or_insert_with(|| Value::Object(Map::new()));
                if let Value::Object(map) = per_symbol {
                    map.insert(duration_ns.to_string(), stream.snapshot_json());
                }
            }
        }
        if !klines.is_empty() {
            snapshot.insert("klines".to_string(), Value::Object(klines));
        }
        if request.topics.contains(&WsTopic::Account) {
            snapshot.insert("account".to_string(), self.market.trading.account_json());
        }
        if request.topics.contains(&WsTopic::Orders) {
            snapshot.insert("orders".to_string(), self.market.trading.orders_json());
        }
        if request.topics.contains(&WsTopic::Trades) {
            snapshot.insert("trades".to_string(), self.market.trading.trades_json());
        }
        if request.topics.contains(&WsTopic::Positions) {
            snapshot.insert(
                "positions".to_string(),
                self.market.trading.positions_json(false),
            );
        }
        Value::Object(snapshot)
    }

    fn trading_view(&mut self, symbols: &[String]) -> TradingView {
        self.ensure_quotes(symbols);
        TradingView {
            account: self.market.trading.account.clone(),
            orders: self.market.trading.orders.clone(),
            positions: self.market.trading.positions.clone(),
            quotes: symbols
                .iter()
                .filter_map(|symbol| {
                    self.market
                        .quotes
                        .get(symbol)
                        .map(|quote| (symbol.clone(), quote.clone()))
                })
                .collect(),
        }
    }

    fn read(&mut self, request: &ReadRequest, status: &Status) -> Value {
        match request {
            ReadRequest::Status => status.readiness_json(),
            ReadRequest::Metrics => self.metrics_json(status),
            ReadRequest::Quote(symbol) => {
                self.ensure_quote(symbol);
                self.market
                    .quote_json(symbol)
                    .unwrap_or_else(|| json!({"instrument_id": symbol}))
            }
            ReadRequest::Quotes(symbols) => {
                self.ensure_quotes(symbols);
                json!({"quotes": self.market.quotes_json(symbols)})
            }
            ReadRequest::Ticks(symbol, limit) => {
                self.ensure_ticks(symbol);
                json!({
                    "instrument_id": symbol,
                    "source": "memory",
                    "ticks": self.market.tick_json(symbol, *limit),
                })
            }
            ReadRequest::Kline {
                symbol,
                duration_ns,
                width,
                limit,
            } => {
                self.ensure_kline(symbol, *duration_ns, *width as i32);
                self.market.kline_json(symbol, *duration_ns, *limit)
            }
            ReadRequest::Accounts => {
                let account = self.market.trading.account_json();
                let ids = if self.account_ids.is_empty() {
                    vec![self.settings.primary_account.clone()]
                } else {
                    self.account_ids.clone()
                };
                let accounts: Vec<Value> = ids
                    .into_iter()
                    .map(|id| {
                        let primary = id == self.settings.primary_account;
                        json!({
                            "account_id": id,
                            "label": "",
                            "primary": primary,
                            "ready": primary && status.ready(),
                            "account": if primary { account.clone() } else { Value::Null },
                        })
                    })
                    .collect();
                json!({
                    "default": self.settings.primary_account,
                    "accounts": accounts,
                })
            }
            ReadRequest::Account => self.market.trading.account_json(),
            ReadRequest::Orders => json!({"orders": self.market.trading.orders_json()}),
            ReadRequest::Trades => json!({"trades": self.market.trading.trades_json()}),
            ReadRequest::Positions => {
                json!({"positions": self.market.trading.positions_json(true)})
            }
            ReadRequest::TradingSnapshot => self.market.trading.trading_snapshot(true),
            ReadRequest::RiskStatus => json!({"rules": self.risk.size()}),
            ReadRequest::Portfolio => {
                let account = self.market.trading.account_json();
                let account_id = self.settings.primary_account.as_str();
                let primary = account_id == self.settings.primary_account;
                let position_map = self.market.trading.positions_json(false);
                let mut account_positions = Vec::new();
                if let Value::Object(positions) = &position_map {
                    for position in positions.values() {
                        account_positions.push(position_row(position, true, account_id));
                    }
                }
                let order_map = self.market.trading.orders_json();
                let mut orders = Vec::new();
                if let Value::Object(orders_map) = &order_map {
                    for (id, order) in orders_map {
                        orders.push(order_row(id, order));
                    }
                }
                let trade_map = self.market.trading.trades_json();
                let mut trades = Vec::new();
                if let Value::Object(trades_map) = &trade_map {
                    for (id, trade) in trades_map {
                        trades.push(trade_row(id, trade));
                    }
                }
                let mut accounts = Map::new();
                accounts.insert(
                    account_id.to_string(),
                    json!({
                        "account": account,
                        "label": "",
                        "primary": primary,
                        "ready": status.ready(),
                        "positions": account_positions,
                        "orders": orders,
                        "trades": trades,
                    }),
                );
                json!({
                    "default": self.settings.primary_account,
                    "accounts": accounts,
                    "positions": account_positions,
                    "totals": {
                        "balance": number_field(&account, "balance"),
                        "available": number_field(&account, "available"),
                        "margin": number_field(&account, "margin"),
                        "float_profit": number_field(&account, "float_profit"),
                        "close_profit": number_field(&account, "close_profit"),
                        "commission": number_field(&account, "commission"),
                    },
                })
            }
        }
    }

    fn metrics_json(&self, status: &Status) -> Value {
        let mut out = status.readiness_json();
        let ipc = json!({
            "md_frames": self.md_frames,
            "td_frames": self.td_frames,
            "md_duplicates": self.md_duplicates,
            "td_duplicates": self.td_duplicates,
            "md_gaps": self.md_gaps,
            "td_gaps": self.td_gaps,
            "md_epoch_changes": self.md_epoch_changes,
            "td_epoch_changes": self.td_epoch_changes,
            "md_resume_requests": self.md_resume_requests,
            "td_resume_requests": self.td_resume_requests,
        });
        out["gateway"] = json!({
            "md": {},
            "td": {},
            "process": {
                "pid": std::process::id(),
                "uptime_ms": self.started_at.elapsed().as_millis() as u64,
                "auth.requests": self.auth_metrics.requests.load(Ordering::Relaxed),
                "auth.errors": self.auth_metrics.errors.load(Ordering::Relaxed),
            },
        });
        out["process"] = json!({});
        out["ws"] = json!({
            "account_hubs": self.settings.account_ids.len().max(1),
            "binary_default": self.settings.ws_binary,
            "clients": self.ws_clients,
            "coalesce_ms": 0,
            "dropped_total": self.ws_dropped,
            "max_clients": self.settings.max_clients,
            "max_queue": self.settings.max_queue,
            "max_queue_bytes": self.settings.max_queue_bytes,
            "peak_queue_bytes": self.ws_metrics.peak_bytes.load(Ordering::Relaxed),
            "peak_queue_messages": self.ws_metrics.peak_messages.load(Ordering::Relaxed),
            "queued_bytes": self.ws_metrics.queued_bytes.load(Ordering::Relaxed),
            "queued_messages": self.ws_metrics.queued_messages.load(Ordering::Relaxed),
            "slow_consumer_close_after": self.settings.slow_consumer_close_after,
            "slow_disconnects": self.ws_slow_closed,
        });
        out["md"]["metrics"] = json!({"ipc": ipc.clone(), "kind": "remote_md"});
        out["td"]["metrics"] = json!({
            "ack_timeout_ms": 20000,
            "ipc": ipc,
            "kind": "remote_td",
        });
        out["tick_fanout"] = json!({"kind": "tick_fanout", "sinks": self.market.ticks.len()});
        out["kline_store"] = json!({"enabled": false});
        out
    }

    fn apply_status(&mut self, update: StatusUpdate) {
        match update {
            StatusUpdate::Connecting => {
                self.status.started = true;
                self.status.closed = false;
                self.status.md_present = true;
                self.status.td_present = true;
                self.status.md_connected = false;
                self.status.td_connected = false;
                self.status.phase = "connecting".to_string();
                self.status.gateway_error.clear();
            }
            StatusUpdate::MarketFrame { seq } => {
                self.status.md_connected = true;
                self.status.md_ready = true;
                self.status.md_seq = seq;
                self.md_frames = self.md_frames.saturating_add(1);
            }
            StatusUpdate::TradeFrame { seq, ready } => {
                self.status.td_connected = ready;
                self.status.td_ready = ready;
                self.status.td_seq = seq;
                self.status.phase = if ready {
                    self.status.expected_disconnect = false;
                    "ready".to_string()
                } else {
                    "login".to_string()
                };
                self.td_frames = self.td_frames.saturating_add(1);
            }
            StatusUpdate::TradeState {
                seq,
                ready,
                phase,
                expected_disconnect,
            } => {
                self.status.td_connected = ready;
                self.status.td_ready = ready;
                self.status.td_seq = seq;
                self.status.phase = phase;
                self.status.expected_disconnect = expected_disconnect;
            }
            StatusUpdate::ResumeAck {
                epoch,
                md_from_seq,
                td_from_seq,
                td_snapshot_required,
                error,
            } => {
                self.status.epoch = epoch;
                self.status.md_seq = md_from_seq;
                self.status.td_seq = td_from_seq;
                self.status.md_connected = true;
                self.status.md_ready = true;
                self.status.expected_disconnect = false;
                self.status.phase = if td_snapshot_required {
                    "login".to_string()
                } else {
                    "ready".to_string()
                };
                self.md_resume_requests = self.md_resume_requests.saturating_add(1);
                self.td_resume_requests = self.td_resume_requests.saturating_add(1);
                self.status.td_ready = !td_snapshot_required;
                if !error.is_empty() {
                    self.status.gateway_error = error;
                }
            }
            StatusUpdate::IpcStats {
                md_duplicates,
                td_duplicates,
                md_gaps,
                td_gaps,
                md_epoch_changes,
                td_epoch_changes,
            } => {
                self.md_duplicates = md_duplicates;
                self.td_duplicates = td_duplicates;
                self.md_gaps = md_gaps;
                self.td_gaps = td_gaps;
                self.md_epoch_changes = md_epoch_changes;
                self.td_epoch_changes = td_epoch_changes;
            }
            StatusUpdate::MdConnecting => {
                self.status.md_present = true;
                self.status.md_connected = false;
                self.status.md_ready = false;
            }
            StatusUpdate::MdResumeAck {
                epoch,
                md_from_seq,
                error,
            } => {
                if !epoch.is_empty() {
                    self.status.epoch = epoch;
                }
                self.status.md_seq = md_from_seq;
                self.status.md_connected = true;
                self.status.md_ready = true;
                self.md_resume_requests = self.md_resume_requests.saturating_add(1);
                if !error.is_empty() {
                    self.status.gateway_error = error;
                }
            }
            StatusUpdate::MdDisconnected { error } => {
                self.status.md_connected = false;
                self.status.md_ready = false;
                if self.status.gateway_error.is_empty() {
                    self.status.gateway_error = error;
                }
            }
            StatusUpdate::MdState {
                ready,
                connected,
                seq,
                error,
            } => {
                self.status.md_present = true;
                self.status.md_ready = ready;
                self.status.md_connected = connected;
                self.status.md_seq = seq;
                if !error.is_empty() {
                    self.status.gateway_error = error;
                }
            }
            StatusUpdate::MdStats {
                duplicates,
                gaps,
                epoch_changes,
            } => {
                self.md_duplicates = duplicates;
                self.md_gaps = gaps;
                self.md_epoch_changes = epoch_changes;
            }
            StatusUpdate::TdConnecting => {
                self.status.td_present = true;
                self.status.td_connected = false;
                self.status.td_ready = false;
                self.status.expected_disconnect = false;
                self.status.phase = "connecting".to_string();
                self.status.gateway_error.clear();
            }
            StatusUpdate::TdResumeAck {
                epoch,
                td_from_seq,
                td_snapshot_required,
                error,
            } => {
                if !epoch.is_empty() {
                    self.status.epoch = epoch;
                }
                self.status.td_seq = td_from_seq;
                self.status.td_connected = true;
                self.status.expected_disconnect = false;
                self.status.td_ready = !td_snapshot_required;
                self.status.phase = if td_snapshot_required {
                    "login".to_string()
                } else {
                    "ready".to_string()
                };
                self.td_resume_requests = self.td_resume_requests.saturating_add(1);
                if !error.is_empty() {
                    self.status.gateway_error = error;
                }
            }
            StatusUpdate::TdDisconnected { error } => {
                self.status.td_connected = false;
                self.status.td_ready = false;
                self.status.phase = "disconnected".to_string();
                self.status.expected_disconnect = false;
                self.status.gateway_error = error;
            }
            StatusUpdate::TdStats {
                duplicates,
                gaps,
                epoch_changes,
            } => {
                self.td_duplicates = duplicates;
                self.td_gaps = gaps;
                self.td_epoch_changes = epoch_changes;
            }
            StatusUpdate::Disconnected { error } => {
                self.status.md_connected = false;
                self.status.md_ready = false;
                self.status.td_connected = false;
                self.status.td_ready = false;
                self.status.phase = "disconnected".to_string();
                self.status.expected_disconnect = false;
                self.status.gateway_error = error;
            }
            StatusUpdate::Closed => self.status.closed = true,
        }
    }
}

fn number_field(entity: &Value, key: &str) -> f64 {
    entity.get(key).and_then(Value::as_f64).unwrap_or(0.0)
}

fn field(entity: &Value, key: &str) -> Value {
    entity.get(key).cloned().unwrap_or(Value::Null)
}

fn position_row(position: &Value, with_account: bool, account_id: &str) -> Value {
    let mut row = json!({
        "instrument_id": field(position, "instrument_id"),
        "volume_long": field(position, "volume_long"),
        "volume_short": field(position, "volume_short"),
        "open_price_long": field(position, "open_price_long"),
        "open_price_short": field(position, "open_price_short"),
        "float_profit": field(position, "float_profit"),
        "last_price": field(position, "last_price"),
    });
    if with_account {
        row["account_id"] = json!(account_id);
    }
    row
}

fn order_row(id: &str, order: &Value) -> Value {
    json!({
        "order_id": if order.get("order_id").is_some() { field(order, "order_id") } else { json!(id) },
        "instrument_id": field(order, "instrument_id"),
        "direction": field(order, "direction"),
        "offset": field(order, "offset"),
        "volume_orign": field(order, "volume_orign"),
        "volume_left": field(order, "volume_left"),
        "status": field(order, "status"),
        "is_dead": field(order, "is_dead"),
        "is_error": field(order, "is_error"),
        "last_msg": field(order, "last_msg"),
    })
}

fn trade_row(id: &str, trade: &Value) -> Value {
    json!({
        "trade_id": if trade.get("trade_id").is_some() { field(trade, "trade_id") } else { json!(id) },
        "order_id": field(trade, "order_id"),
        "instrument_id": field(trade, "instrument_id"),
        "direction": field(trade, "direction"),
        "offset": field(trade, "offset"),
        "price": field(trade, "price"),
        "volume": field(trade, "volume"),
    })
}

async fn run_actor(
    mut rx: mpsc::Receiver<Command>,
    events: broadcast::Sender<Arc<NodeEvent>>,
    settings: Arc<ServeSettings>,
    market_channel: MarketChannel,
    ws_metrics: Arc<WsMetrics>,
    auth_metrics: Arc<AuthMetrics>,
) {
    let account_id = settings.primary_account.clone();
    let account_ids = if settings.account_ids.is_empty() {
        vec![account_id.clone()]
    } else {
        settings.account_ids.clone()
    };
    let mut actor = ActorState {
        market: MarketState::new(),
        status: Status::default(),
        subscriptions: SubscriptionBook::default(),
        market_channel,
        account_id,
        account_ids,
        events: events.clone(),
        settings,
        started_at: Instant::now(),
        ws_clients: 0,
        ws_dropped: 0,
        ws_slow_closed: 0,
        md_frames: 0,
        td_frames: 0,
        md_resume_requests: 0,
        td_resume_requests: 0,
        md_duplicates: 0,
        td_duplicates: 0,
        md_gaps: 0,
        td_gaps: 0,
        md_epoch_changes: 0,
        td_epoch_changes: 0,
        risk: RiskManager::default(),
        ws_metrics,
        auth_metrics,
    };
    let preload = actor.settings.symbols.clone();
    actor.ensure_quotes(&preload);
    tracing::info!(
        account = %actor.settings.primary_account,
        symbols = preload.len(),
        account_ids = actor.settings.account_ids.len(),
        "node actor started"
    );
    while let Some(command) = rx.recv().await {
        match command {
            Command::EnsureQuotes(symbols) => {
                tracing::debug!(symbols = symbols.len(), "ensure quotes");
                actor.ensure_quotes(&symbols)
            }
            Command::EnsureTicks(symbol) => {
                tracing::debug!(%symbol, "ensure ticks");
                actor.ensure_ticks(&symbol)
            }
            Command::EnsureKline {
                symbol,
                duration_ns,
                view_width,
            } => {
                tracing::debug!(%symbol, duration_ns, view_width, "ensure kline");
                actor.ensure_kline(&symbol, duration_ns, view_width)
            }
            Command::WsAdd { symbols, klines } => {
                tracing::debug!(symbols = symbols.len(), klines = klines.len(), "WS add");
                actor.ws_add(&symbols, &klines);
            }
            Command::WsRemove { symbols, klines } => {
                tracing::debug!(symbols = symbols.len(), klines = klines.len(), "WS remove");
                actor.ws_remove(&symbols, &klines)
            }
            Command::Snapshot { request, reply } => {
                tracing::debug!(topics = request.topics.len(), "snapshot requested");
                let _ = reply.send(actor.snapshot(&request));
            }
            Command::TradingView { symbols, reply } => {
                let _ = reply.send(Ok(actor.trading_view(&symbols)));
            }
            Command::RiskCheck { order, reply } => {
                let _ = reply.send(Ok(actor.risk.check_insert(&order)));
            }
            Command::RiskOnInsert(order) => actor.risk.on_insert(&order),
            Command::RiskReserve { order, reply } => {
                let _ = reply.send(Ok(actor.risk.reserve(&order)));
            }
            Command::RiskCommit(reservation) => actor.risk.commit(&reservation),
            Command::RiskRelease(reservation) => actor.risk.release(&reservation),
            Command::RiskAdd { spec, reply } => {
                let result = actor.risk.add(spec).map(|()| actor.risk.size());
                let _ = reply.send(Ok(result));
            }
            Command::RiskClear { reply } => {
                actor.risk.clear();
                let _ = reply.send(Ok(0));
            }
            Command::Read { request, reply } => {
                let status = actor.status.clone();
                let value = actor.read(&request, &status);
                let _ = reply.send(Ok(value));
            }
            Command::ApplyMarket(patch) => {
                tracing::trace!(
                    quotes = patch.quotes.len(),
                    klines = patch.klines.len(),
                    "applying market patch"
                );
                let delta = actor.market.apply_market_patch(&patch);
                if !delta.is_empty() {
                    tracing::debug!(
                        quotes = delta.quotes.len(),
                        klines = delta.klines.len(),
                        "market delta"
                    );
                    let _ = actor.events.send(Arc::new(NodeEvent::Market(delta)));
                }
            }
            Command::ApplyTrade { data, reset } => {
                if !actor
                    .market
                    .trading
                    .apply_trade_patch(&data, reset)
                    .is_empty()
                {
                    tracing::debug!(reset, "trading snapshot changed");
                    let _ = actor.events.send(Arc::new(NodeEvent::Trading(Box::new(
                        actor.market.trading.clone(),
                    ))));
                }
            }
            Command::Status(update) => actor.apply_status(update),
            Command::SetAccountIds(ids) => {
                actor.account_ids = ids;
            }
            Command::Shutdown => {
                actor.status.closed = true;
                break;
            }
            Command::WsJoin { reply } => {
                let accepted = actor.ws_clients < actor.settings.max_clients.max(1);
                if accepted {
                    actor.ws_clients += 1;
                }
                let _ = reply.send(accepted);
            }
            Command::WsLeave => {
                actor.ws_clients = actor.ws_clients.saturating_sub(1);
            }
            Command::WsDrop => {
                actor.ws_dropped = actor.ws_dropped.saturating_add(1);
            }
            Command::WsSlowClose => {
                actor.ws_slow_closed = actor.ws_slow_closed.saturating_add(1);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn settings(account: &str) -> ServeSettings {
        ServeSettings {
            primary_account: account.to_string(),
            default_account: account.to_string(),
            account_ids: vec!["a".to_string(), "b".to_string()],
            ..ServeSettings::default()
        }
    }

    #[tokio::test]
    async fn routes_to_selected_account() {
        let (ipc_a, _rx_a) = tqsdk_ipc::channel();
        let (ipc_b, _rx_b) = tqsdk_ipc::channel();
        let actor_a = ActorHandle::spawn(settings("a"), ipc_a);
        let actor_b = ActorHandle::spawn(settings("b"), ipc_b);
        let mut accounts = BTreeMap::new();
        accounts.insert("a".to_string(), actor_a.clone());
        accounts.insert("b".to_string(), actor_b);
        let router = actor_a.with_accounts(accounts);
        assert!(router.has_account("b"));
        assert!(!router.has_account("missing"));
        CURRENT_ACCOUNT
            .scope("b".to_string(), async {
                assert_eq!(router.settings().primary_account, "b");
            })
            .await;
        assert_eq!(router.settings().primary_account, "a");
    }

    #[test]
    fn settings_debug_redacts_tokens() {
        let settings = ServeSettings {
            auth_token: Some("http-secret".to_string()),
            archive_token: Some("archive-secret".to_string()),
            ..ServeSettings::default()
        };
        let text = format!("{settings:?}");
        assert!(text.contains("<redacted>"));
        assert!(!text.contains("http-secret"));
        assert!(!text.contains("archive-secret"));
    }

    #[tokio::test]
    async fn td_resume_without_snapshot_restores_ready_status() {
        let (ipc, _rx) = tqsdk_ipc::channel();
        let actor = ActorHandle::spawn(settings("a"), ipc);
        actor
            .status(StatusUpdate::MarketFrame { seq: 1 })
            .await
            .unwrap();
        actor
            .status(StatusUpdate::TradeFrame {
                seq: 1,
                ready: true,
            })
            .await
            .unwrap();
        let status = actor.read(ReadRequest::Status).await.unwrap();
        assert_eq!(status["ready"], true);

        actor
            .status(StatusUpdate::TdDisconnected {
                error: "td ipc heartbeat timeout".to_string(),
            })
            .await
            .unwrap();
        let status = actor.read(ReadRequest::Status).await.unwrap();
        assert_eq!(status["ready"], false);
        assert_eq!(status["td"]["ready"], false);

        actor
            .status(StatusUpdate::TdResumeAck {
                epoch: "gw-rust-test".to_string(),
                td_from_seq: 2,
                td_snapshot_required: false,
                error: String::new(),
            })
            .await
            .unwrap();
        let status = actor.read(ReadRequest::Status).await.unwrap();
        assert_eq!(status["ready"], true);
        assert_eq!(status["td"]["ready"], true);
        assert_eq!(status["td"]["phase"], "ready");

        actor
            .status(StatusUpdate::TdResumeAck {
                epoch: "gw-rust-test".to_string(),
                td_from_seq: 2,
                td_snapshot_required: true,
                error: String::new(),
            })
            .await
            .unwrap();
        let status = actor.read(ReadRequest::Status).await.unwrap();
        assert_eq!(status["ready"], false);
        assert_eq!(status["td"]["ready"], false);
        assert_eq!(status["td"]["phase"], "login");
    }

    #[tokio::test]
    async fn combined_resume_without_snapshot_restores_td_ready_status() {
        let (ipc, _rx) = tqsdk_ipc::channel();
        let actor = ActorHandle::spawn(settings("a"), ipc);
        actor
            .status(StatusUpdate::Disconnected {
                error: "ipc disconnected".to_string(),
            })
            .await
            .unwrap();
        let status = actor.read(ReadRequest::Status).await.unwrap();
        assert_eq!(status["ready"], false);

        actor
            .status(StatusUpdate::ResumeAck {
                epoch: "gw-rust-test".to_string(),
                md_from_seq: 1,
                td_from_seq: 1,
                td_snapshot_required: false,
                error: String::new(),
            })
            .await
            .unwrap();
        let status = actor.read(ReadRequest::Status).await.unwrap();
        assert_eq!(status["ready"], true);
        assert_eq!(status["td"]["ready"], true);
        assert_eq!(status["td"]["phase"], "ready");
    }
}
