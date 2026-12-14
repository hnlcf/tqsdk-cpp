use std::collections::{BTreeMap, BTreeSet};
use std::time::{Duration, Instant};

use serde::Deserialize;
use serde_json::{Value, json};
use tokio::sync::{mpsc, oneshot};

use crate::actor::ActorHandle;
use crate::trading::{InsertOrderRequest, TradingService};
use thiserror::Error;
use tqsdk_ipc::{AdvancedOrder, Direction, Offset, PriceType, TimeCondition, VolumeCondition};

#[derive(Debug, Error)]
pub enum TaskError {
    #[error("{0}")]
    NotFound(String),
    #[error("{0}")]
    BadRequest(String),
    #[error("task manager unavailable")]
    Unavailable,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize, Default)]
pub enum TaskPriceMode {
    #[default]
    ACTIVE,
    PASSIVE,
    CUSTOM,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize, serde::Serialize, Default)]
pub enum AlgoKind {
    #[default]
    ICEBERG,
    #[serde(rename = "ENHANCED_ICEBERG")]
    EnhancedIceberg,
    TWAP,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize, Default)]
pub enum AlgoPriceMode {
    ACTIVE,
    #[default]
    PASSIVE,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum AlgoStatus {
    #[default]
    RUNNING,
    COMPLETED,
    CANCELLED,
    FAILED,
}

impl serde::Serialize for AlgoStatus {
    fn serialize<S: serde::Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_str(match self {
            Self::RUNNING => "RUNNING",
            Self::COMPLETED => "COMPLETED",
            Self::CANCELLED => "CANCELLED",
            Self::FAILED => "FAILED",
        })
    }
}

#[derive(Debug, Clone, Deserialize, Default)]
pub struct TargetTaskRequest {
    #[serde(default)]
    pub symbol: String,
    #[serde(default)]
    pub target_volume: i64,
    #[serde(default)]
    pub mode: TaskPriceMode,
    #[serde(default)]
    pub max_volume: u64,
}

#[derive(Debug, Clone, Deserialize, Default)]
pub struct OrderTaskRequest {
    #[serde(default)]
    pub order: InsertOrderRequest,
}

#[derive(Debug, Clone, Deserialize)]
pub struct AlgoTaskRequest {
    #[serde(default)]
    pub order: InsertOrderRequest,
    #[serde(default)]
    pub algo: AlgoKind,
    #[serde(default)]
    pub price_mode: AlgoPriceMode,
    #[serde(default = "default_display_volume")]
    pub display_volume: u64,
    #[serde(default = "default_levels")]
    pub levels: u32,
    #[serde(default = "default_duration")]
    pub duration_sec: u32,
    #[serde(default = "default_interval")]
    pub interval_sec: u32,
    #[serde(default)]
    pub price_offset_ticks: f64,
    #[serde(default = "default_max_children")]
    pub max_children: u32,
}

impl Default for AlgoTaskRequest {
    fn default() -> Self {
        Self {
            order: InsertOrderRequest::default(),
            algo: AlgoKind::ICEBERG,
            price_mode: AlgoPriceMode::PASSIVE,
            display_volume: default_display_volume(),
            levels: default_levels(),
            duration_sec: default_duration(),
            interval_sec: default_interval(),
            price_offset_ticks: 0.0,
            max_children: default_max_children(),
        }
    }
}

fn default_display_volume() -> u64 {
    1
}
fn default_levels() -> u32 {
    2
}
fn default_duration() -> u32 {
    300
}
fn default_interval() -> u32 {
    10
}
fn default_max_children() -> u32 {
    1000
}

#[derive(Debug, Clone)]
struct TargetState {
    symbol: String,
    target_volume: i64,
    mode: TaskPriceMode,
    max_volume: u64,
    active_orders: BTreeSet<String>,
}

#[derive(Debug, Clone)]
struct OrderState {
    request: InsertOrderRequest,
    desired: u64,
    filled: u64,
    attempts: u32,
    active_order: Option<String>,
}

#[derive(Debug, Clone)]
struct AlgoState {
    request: AlgoTaskRequest,
    status: AlgoStatus,
    filled: u64,
    children_sent: u64,
    children_count: u32,
    active_children: BTreeMap<String, u64>,
    started: Instant,
    next_slice: Instant,
    message: String,
}

enum TaskCommand {
    CreateTarget {
        request: TargetTaskRequest,
        reply: oneshot::Sender<Result<Value, TaskError>>,
    },
    DeleteTarget {
        id: String,
        reply: oneshot::Sender<Result<Value, TaskError>>,
    },
    CreateOrder {
        request: OrderTaskRequest,
        reply: oneshot::Sender<Result<Value, TaskError>>,
    },
    DeleteOrder {
        id: String,
        reply: oneshot::Sender<Result<Value, TaskError>>,
    },
    CreateAlgo {
        request: AlgoTaskRequest,
        reply: oneshot::Sender<Result<Value, TaskError>>,
    },
    DeleteAlgo {
        id: String,
        reply: oneshot::Sender<Result<Value, TaskError>>,
    },
    ListTasks {
        reply: oneshot::Sender<Value>,
    },
    ListAlgos {
        reply: oneshot::Sender<Value>,
    },
}

#[derive(Clone)]
pub struct TaskManager {
    managers: std::sync::Arc<BTreeMap<String, mpsc::Sender<TaskCommand>>>,
    primary: String,
}

impl TaskManager {
    pub fn spawn(actor: ActorHandle) -> Self {
        let primary = actor.settings().primary_account.clone();
        let mut managers = BTreeMap::new();
        for account in actor.account_ids() {
            let account_actor = actor.account(&account);
            let trading = TradingService::new(account_actor.clone());
            let (tx, rx) = mpsc::channel(256);
            tokio::spawn(run_manager(rx, account_actor, trading));
            managers.insert(account, tx);
        }
        Self {
            managers: std::sync::Arc::new(managers),
            primary,
        }
    }

    fn sender(&self) -> Result<&mpsc::Sender<TaskCommand>, TaskError> {
        let account = crate::actor::CURRENT_ACCOUNT.try_with(Clone::clone).ok();
        match account {
            Some(account) => self.managers.get(&account).ok_or(TaskError::Unavailable),
            None => self
                .managers
                .get(&self.primary)
                .ok_or(TaskError::Unavailable),
        }
    }

    async fn send(&self, command: TaskCommand) -> Result<(), TaskError> {
        self.sender()?
            .send(command)
            .await
            .map_err(|_| TaskError::Unavailable)
    }

    async fn reply<T>(rx: oneshot::Receiver<Result<T, TaskError>>) -> Result<T, TaskError> {
        rx.await.map_err(|_| TaskError::Unavailable)?
    }

    pub async fn create_target(&self, request: TargetTaskRequest) -> Result<Value, TaskError> {
        let (reply, rx) = oneshot::channel();
        self.send(TaskCommand::CreateTarget { request, reply })
            .await?;
        Self::reply(rx).await
    }

    pub async fn delete_target(&self, id: String) -> Result<Value, TaskError> {
        let (reply, rx) = oneshot::channel();
        self.send(TaskCommand::DeleteTarget { id, reply }).await?;
        Self::reply(rx).await
    }

    pub async fn create_order(&self, request: OrderTaskRequest) -> Result<Value, TaskError> {
        let (reply, rx) = oneshot::channel();
        self.send(TaskCommand::CreateOrder { request, reply })
            .await?;
        Self::reply(rx).await
    }

    pub async fn delete_order(&self, id: String) -> Result<Value, TaskError> {
        let (reply, rx) = oneshot::channel();
        self.send(TaskCommand::DeleteOrder { id, reply }).await?;
        Self::reply(rx).await
    }

    pub async fn create_algo(&self, request: AlgoTaskRequest) -> Result<Value, TaskError> {
        let (reply, rx) = oneshot::channel();
        self.send(TaskCommand::CreateAlgo { request, reply })
            .await?;
        Self::reply(rx).await
    }

    pub async fn delete_algo(&self, id: String) -> Result<Value, TaskError> {
        let (reply, rx) = oneshot::channel();
        self.send(TaskCommand::DeleteAlgo { id, reply }).await?;
        Self::reply(rx).await
    }

    pub async fn list(&self) -> Result<Value, TaskError> {
        let (reply, rx) = oneshot::channel();
        self.send(TaskCommand::ListTasks { reply }).await?;
        rx.await.map_err(|_| TaskError::Unavailable)
    }

    pub async fn list_algos(&self) -> Result<Value, TaskError> {
        let (reply, rx) = oneshot::channel();
        self.send(TaskCommand::ListAlgos { reply }).await?;
        rx.await.map_err(|_| TaskError::Unavailable)
    }
}

struct Manager {
    actor: ActorHandle,
    trading: TradingService,
    targets: BTreeMap<String, TargetState>,
    orders: BTreeMap<String, OrderState>,
    algos: BTreeMap<String, AlgoState>,
    seq: u64,
    account: String,
}

impl Manager {
    fn next_id(&mut self, prefix: &str) -> String {
        self.seq = self.seq.saturating_add(1);
        format!("{prefix}-{}", self.seq)
    }

    fn task_list(&self) -> Value {
        let targets: Vec<Value> = self
            .targets
            .iter()
            .map(|(id, task)| {
                json!({
                    "task_id": id,
                    "account": self.account,
                    "active": true,
                    "target_volume": task.target_volume,
                })
            })
            .collect();
        let orders: Vec<Value> = self
            .orders
            .iter()
            .map(|(id, task)| {
                json!({
                    "task_id": id,
                    "account": self.account,
                    "active": task.active_order.is_some() || task.filled < task.desired,
                    "filled_volume": task.filled,
                })
            })
            .collect();
        let algos: Vec<Value> = self
            .algos
            .iter()
            .map(|(id, task)| {
                let mut snapshot = algo_snapshot(id, task, &self.account);
                snapshot["task_id"] = json!(id);
                snapshot["account"] = json!(self.account);
                snapshot
            })
            .collect();
        json!({
            "account": self.account,
            "targets": targets,
            "orders": orders,
            "algos": algos,
        })
    }

    fn algo_list(&self) -> Value {
        let algos: Vec<Value> = self
            .algos
            .iter()
            .map(|(id, task)| {
                let mut snapshot = algo_snapshot(id, task, &self.account);
                snapshot["task_id"] = json!(id);
                snapshot["account"] = json!(self.account);
                snapshot
            })
            .collect();
        json!({"account": self.account, "algos": algos})
    }

    async fn rebalance(&mut self) {
        self.rebalance_targets().await;
        self.rebalance_orders().await;
        self.rebalance_algos().await;
    }

    async fn rebalance_targets(&mut self) {
        let ids: Vec<String> = self.targets.keys().cloned().collect();
        for id in ids {
            let Some(state) = self.targets.get(&id).cloned() else {
                continue;
            };
            let view = match self.actor.trading_view(vec![state.symbol.clone()]).await {
                Ok(view) => view,
                Err(_) => continue,
            };
            let mut alive = BTreeSet::new();
            for order_id in &state.active_orders {
                if let Some(order) = view.orders.get(order_id)
                    && !is_dead(order)
                {
                    alive.insert(order_id.clone());
                }
            }
            if let Some(task) = self.targets.get_mut(&id) {
                task.active_orders = alive;
            }
            if !self.targets[&id].active_orders.is_empty() {
                continue;
            }
            let Some(quote) = view.quotes.get(&state.symbol) else {
                continue;
            };
            let position = view.positions.get(&state.symbol);
            let long = position.and_then(|p| p.get_u64("volume_long")).unwrap_or(0) as i64;
            let short = position
                .and_then(|p| p.get_u64("volume_short"))
                .unwrap_or(0) as i64;
            let net = long - short;
            let delta = state.target_volume - net;
            if delta == 0 {
                continue;
            }
            let direction = if delta > 0 {
                Direction::BUY
            } else {
                Direction::SELL
            };
            let price = task_price(quote, direction, state.mode == TaskPriceMode::PASSIVE);
            let Some(price) = price else {
                continue;
            };
            let mut qty = delta.unsigned_abs();
            let offset = if delta > 0 && short > 0 {
                qty = qty.min(short as u64);
                Offset::CLOSE
            } else if delta < 0 && long > 0 {
                qty = qty.min(long as u64);
                Offset::CLOSE
            } else {
                Offset::OPEN
            };
            if state.max_volume > 0 {
                qty = qty.min(state.max_volume);
            }
            if qty == 0 {
                continue;
            }
            let request = task_order(&state.symbol, direction, offset, qty, price);
            if let Ok(value) = self.trading.insert(request).await
                && value["success"].as_bool().unwrap_or(false)
                && let Some(order_id) = value["order_id"].as_str()
                && let Some(task) = self.targets.get_mut(&id)
            {
                task.active_orders.insert(order_id.to_string());
            }
        }
    }

    async fn rebalance_orders(&mut self) {
        let ids: Vec<String> = self.orders.keys().cloned().collect();
        for id in ids {
            let Some(state) = self.orders.get(&id).cloned() else {
                continue;
            };
            let view = match self
                .actor
                .trading_view(vec![state.request.instrument_id.clone()])
                .await
            {
                Ok(view) => view,
                Err(_) => continue,
            };
            if let Some(order_id) = state.active_order.as_ref() {
                let Some(order) = view.orders.get(order_id) else {
                    if let Some(task) = self.orders.get_mut(&id) {
                        task.active_order = None;
                    }
                    continue;
                };
                if !is_dead(order) {
                    continue;
                }
                let filled = order
                    .get_u64("volume_orign")
                    .unwrap_or(0)
                    .saturating_sub(order.get_u64("volume_left").unwrap_or(0));
                if let Some(task) = self.orders.get_mut(&id) {
                    task.filled = task.filled.saturating_add(filled);
                    task.active_order = None;
                    task.attempts = task.attempts.saturating_add(1);
                }
            }
            let task = match self.orders.get(&id) {
                Some(task) => task.clone(),
                None => continue,
            };
            if task.filled >= task.desired || task.attempts > 20 {
                continue;
            }
            let mut request = task.request.clone();
            request.volume = task.desired - task.filled;
            if request.limit_price.is_none() {
                request.limit_price =
                    executable_price(view.quotes.get(&request.instrument_id), request.direction);
            }
            if let Ok(value) = self.trading.insert(request).await
                && value["success"].as_bool().unwrap_or(false)
                && let Some(order_id) = value["order_id"].as_str()
                && let Some(task) = self.orders.get_mut(&id)
            {
                task.active_order = Some(order_id.to_string());
            }
        }
    }

    async fn rebalance_algos(&mut self) {
        let ids: Vec<String> = self.algos.keys().cloned().collect();
        for id in ids {
            let Some(state) = self.algos.get(&id).cloned() else {
                continue;
            };
            if state.status != AlgoStatus::RUNNING {
                continue;
            }
            let view = match self
                .actor
                .trading_view(vec![state.request.order.instrument_id.clone()])
                .await
            {
                Ok(view) => view,
                Err(_) => continue,
            };
            let mut active = BTreeMap::new();
            let mut filled = state.filled;
            for (order_id, volume) in &state.active_children {
                match view.orders.get(order_id) {
                    Some(order) if !is_dead(order) => {
                        active.insert(order_id.clone(), *volume);
                    }
                    Some(order) => {
                        filled = filled.saturating_add(
                            order
                                .get_u64("volume_orign")
                                .unwrap_or(0)
                                .saturating_sub(order.get_u64("volume_left").unwrap_or(0)),
                        );
                    }
                    None => {}
                }
            }
            let mut task = match self.algos.get(&id) {
                Some(task) => task.clone(),
                None => continue,
            };
            task.active_children = active;
            task.filled = filled;
            if task.filled >= task.request.order.volume {
                task.status = AlgoStatus::COMPLETED;
                let kind = match task.request.algo {
                    AlgoKind::ICEBERG => "冰山下单",
                    AlgoKind::EnhancedIceberg => "高效冰山",
                    AlgoKind::TWAP => "定时拆单",
                };
                task.message = format!(
                    "{kind}完成：成交 {}/{} 手",
                    task.filled, task.request.order.volume
                );
                self.algos.insert(id, task);
                continue;
            }
            let quote = view.quotes.get(&task.request.order.instrument_id);
            let Some(quote) = quote else {
                self.algos.insert(id, task);
                continue;
            };
            let remaining = task.request.order.volume.saturating_sub(task.children_sent);
            if remaining == 0 {
                self.algos.insert(id, task);
                continue;
            }
            let mode = task.request.price_mode;
            let direction = task.request.order.direction;
            let base = task_price(quote, direction, mode == AlgoPriceMode::PASSIVE);
            let Some(base) = base else {
                self.algos.insert(id, task);
                continue;
            };
            let tick = quote.f64("price_tick").filter(|v| *v > 0.0).unwrap_or(1.0);
            let send = |task: &mut AlgoState, qty: u64, level: u32| {
                let sign = if direction == Direction::BUY {
                    1.0
                } else {
                    -1.0
                };
                let price = base + sign * task.request.price_offset_ticks * tick
                    - sign * f64::from(level) * tick;
                let mut request = task.request.order.clone();
                request.volume = qty;
                request.price_type = PriceType::LIMIT;
                request.limit_price = Some(price);
                request.exchange_id = request
                    .instrument_id
                    .split('.')
                    .next()
                    .unwrap_or("")
                    .to_string();
                request
            };
            match task.request.algo {
                AlgoKind::EnhancedIceberg => {
                    while task.active_children.len() < task.request.levels.max(1) as usize
                        && task.children_count < task.request.max_children
                        && task.children_sent < task.request.order.volume
                    {
                        let qty = task
                            .request
                            .display_volume
                            .min(task.request.order.volume - task.children_sent);
                        if qty == 0 {
                            break;
                        }
                        let level = task.active_children.len() as u32;
                        let request = send(&mut task, qty, level);
                        if let Ok(value) = self.trading.insert(request).await
                            && value["success"].as_bool().unwrap_or(false)
                            && let Some(order_id) = value["order_id"].as_str()
                        {
                            task.children_sent += qty;
                            task.children_count += 1;
                            task.active_children.insert(order_id.to_string(), qty);
                        } else {
                            break;
                        }
                    }
                }
                AlgoKind::TWAP => {
                    let interval = Duration::from_secs(u64::from(task.request.interval_sec.max(1)));
                    let duration = Duration::from_secs(u64::from(task.request.duration_sec.max(1)));
                    if task.started.elapsed() > duration {
                        task.status = AlgoStatus::FAILED;
                        task.message = "TWAP 超时".to_string();
                    } else if Instant::now() >= task.next_slice
                        && task.children_sent < task.request.order.volume
                        && task.children_count < task.request.max_children
                    {
                        let qty = task
                            .request
                            .display_volume
                            .min(task.request.order.volume - task.children_sent);
                        if qty > 0 {
                            let request = send(&mut task, qty, 0);
                            if let Ok(value) = self.trading.insert(request).await
                                && value["success"].as_bool().unwrap_or(false)
                                && let Some(order_id) = value["order_id"].as_str()
                            {
                                task.children_sent += qty;
                                task.children_count += 1;
                                task.active_children.insert(order_id.to_string(), qty);
                                task.next_slice = Instant::now() + interval;
                            }
                        }
                    }
                }
                AlgoKind::ICEBERG => {
                    if task.active_children.is_empty()
                        && task.children_count < task.request.max_children
                    {
                        let qty = task
                            .request
                            .display_volume
                            .min(task.request.order.volume - task.children_sent);
                        if qty > 0 {
                            let request = send(&mut task, qty, 0);
                            if let Ok(value) = self.trading.insert(request).await
                                && value["success"].as_bool().unwrap_or(false)
                                && let Some(order_id) = value["order_id"].as_str()
                            {
                                task.children_sent += qty;
                                task.children_count += 1;
                                task.active_children.insert(order_id.to_string(), qty);
                            }
                        }
                    }
                }
            }
            self.algos.insert(id, task);
        }
    }
}

async fn run_manager(
    mut rx: mpsc::Receiver<TaskCommand>,
    actor: ActorHandle,
    trading: TradingService,
) {
    let mut events = actor.subscribe_events();
    let mut manager = Manager {
        actor: actor.clone(),
        trading,
        targets: BTreeMap::new(),
        orders: BTreeMap::new(),
        algos: BTreeMap::new(),
        seq: 0,
        account: actor.settings().primary_account.clone(),
    };
    let mut tick = tokio::time::interval(Duration::from_millis(250));
    tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
    loop {
        tokio::select! {
            command = rx.recv() => {
                let Some(command) = command else { break; };
                match command {
                    TaskCommand::CreateTarget { request, reply } => {
                        let result = create_target(&mut manager, request);
                        let ok = result.is_ok();
                        let _ = reply.send(result);
                        if ok {
                            manager.rebalance().await;
                        }
                    }
                    TaskCommand::DeleteTarget { id, reply } => {
                        let result = delete_target(&mut manager, id).await;
                        let _ = reply.send(result);
                    }
                    TaskCommand::CreateOrder { request, reply } => {
                        let result = create_order(&mut manager, request);
                        let ok = result.is_ok();
                        let _ = reply.send(result);
                        if ok {
                            manager.rebalance().await;
                        }
                    }
                    TaskCommand::DeleteOrder { id, reply } => {
                        let result = delete_order(&mut manager, id).await;
                        let _ = reply.send(result);
                    }
                    TaskCommand::CreateAlgo { request, reply } => {
                        let result = create_algo(&mut manager, request);
                        let ok = result.is_ok();
                        let _ = reply.send(result);
                        if ok {
                            manager.rebalance().await;
                        }
                    }
                    TaskCommand::DeleteAlgo { id, reply } => {
                        let result = delete_algo(&mut manager, id).await;
                        let _ = reply.send(result);
                    }
                    TaskCommand::ListTasks { reply } => {
                        let _ = reply.send(manager.task_list());
                    }
                    TaskCommand::ListAlgos { reply } => {
                        let _ = reply.send(manager.algo_list());
                    }
                }
            }
            _ = events.recv() => {
                // Coalesce bursts of market/trade events into a single pass.
                while events.try_recv().is_ok() {}
                manager.rebalance().await;
            }
            _ = tick.tick() => {
                while events.try_recv().is_ok() {}
                manager.rebalance().await;
            }
        }
    }
}

fn create_target(manager: &mut Manager, request: TargetTaskRequest) -> Result<Value, TaskError> {
    if request.symbol.is_empty() {
        return Err(TaskError::BadRequest("symbol is required".to_string()));
    }
    if request.mode == TaskPriceMode::CUSTOM {
        return Err(TaskError::BadRequest(
            "CUSTOM mode requires a custom price provider, which is not configured".to_string(),
        ));
    }
    let id = manager.next_id("target");
    manager.targets.insert(
        id.clone(),
        TargetState {
            symbol: request.symbol.clone(),
            target_volume: request.target_volume,
            mode: request.mode,
            max_volume: request.max_volume,
            active_orders: BTreeSet::new(),
        },
    );
    Ok(json!({
        "success": true,
        "task_id": id,
        "account": manager.account,
        "symbol": request.symbol,
        "target_volume": request.target_volume,
    }))
}

async fn delete_target(manager: &mut Manager, id: String) -> Result<Value, TaskError> {
    let Some(task) = manager.targets.remove(&id) else {
        return Err(TaskError::NotFound("target task not found".to_string()));
    };
    for order_id in task.active_orders {
        let _ = manager.trading.cancel(order_id).await;
    }
    Ok(json!({"success": true, "task_id": id, "account": manager.account}))
}

fn create_order(manager: &mut Manager, request: OrderTaskRequest) -> Result<Value, TaskError> {
    if request.order.instrument_id.is_empty() || request.order.volume == 0 {
        return Err(TaskError::BadRequest("invalid order task".to_string()));
    }
    let id = manager.next_id("order");
    let desired = request.order.volume;
    manager.orders.insert(
        id.clone(),
        OrderState {
            request: request.order,
            desired,
            filled: 0,
            attempts: 0,
            active_order: None,
        },
    );
    Ok(json!({"success": true, "task_id": id, "account": manager.account}))
}

async fn delete_order(manager: &mut Manager, id: String) -> Result<Value, TaskError> {
    let Some(task) = manager.orders.remove(&id) else {
        return Err(TaskError::NotFound("order task not found".to_string()));
    };
    if let Some(order_id) = task.active_order {
        let _ = manager.trading.cancel(order_id).await;
    }
    Ok(json!({"success": true, "task_id": id, "account": manager.account}))
}

fn create_algo(manager: &mut Manager, request: AlgoTaskRequest) -> Result<Value, TaskError> {
    if request.order.instrument_id.is_empty() || request.order.volume == 0 {
        return Err(TaskError::BadRequest(
            "order.instrument_id and order.volume are required".to_string(),
        ));
    }
    if request.display_volume == 0 {
        return Err(TaskError::BadRequest(
            "display_volume must be positive".to_string(),
        ));
    }
    if request.levels == 0 || request.levels > 8 {
        return Err(TaskError::BadRequest("levels must be in 1..8".to_string()));
    }
    if request.algo == AlgoKind::TWAP
        && (request.duration_sec == 0
            || request.interval_sec == 0
            || request.interval_sec > request.duration_sec)
    {
        return Err(TaskError::BadRequest(
            "TWAP duration_sec/interval_sec is invalid".to_string(),
        ));
    }
    let id = manager.next_id("algo");
    let task = AlgoState {
        request: request.clone(),
        status: AlgoStatus::RUNNING,
        filled: 0,
        children_sent: 0,
        children_count: 0,
        active_children: BTreeMap::new(),
        started: Instant::now(),
        next_slice: Instant::now() + Duration::from_secs(u64::from(request.interval_sec.max(1))),
        message: String::new(),
    };
    let mut snapshot = algo_snapshot(&id, &task, &manager.account);
    snapshot["task_id"] = json!(id);
    snapshot["account"] = json!(manager.account);
    manager.algos.insert(id.clone(), task);
    Ok(json!({
        "success": true,
        "task_id": id,
        "account": manager.account,
        "algo": request.algo,
        "snapshot": snapshot,
    }))
}

async fn delete_algo(manager: &mut Manager, id: String) -> Result<Value, TaskError> {
    let Some(task) = manager.algos.remove(&id) else {
        return Err(TaskError::NotFound("algorithm task not found".to_string()));
    };
    for order_id in task.active_children.keys() {
        let _ = manager.trading.cancel(order_id.clone()).await;
    }
    Ok(json!({"success": true, "task_id": id, "account": manager.account}))
}

fn algo_snapshot(id: &str, task: &AlgoState, _account: &str) -> Value {
    let _ = id;
    json!({
        "algo": task.request.algo,
        "status": task.status,
        "symbol": task.request.order.instrument_id,
        "direction": task.request.order.direction,
        "offset": task.request.order.offset,
        "target_volume": task.request.order.volume,
        "filled_volume": task.filled,
        "children_sent": task.children_sent,
        "active_volume": task.active_children.values().sum::<u64>(),
        "active_children": task.active_children.len(),
        "elapsed_ms": task.started.elapsed().as_millis() as u64,
        "message": task.message.clone(),
    })
}

fn is_dead(order: &tqsdk_domain::Entity) -> bool {
    matches!(order.get("is_dead"), Some(tqsdk_domain::Scalar::Bool(true)))
}

fn task_order(
    symbol: &str,
    direction: Direction,
    offset: Offset,
    volume: u64,
    price: f64,
) -> InsertOrderRequest {
    InsertOrderRequest {
        instrument_id: symbol.to_string(),
        exchange_id: symbol.split('.').next().unwrap_or("").to_string(),
        direction,
        offset,
        price_type: PriceType::LIMIT,
        limit_price: Some(price),
        time_cond: TimeCondition::GFD,
        volume_cond: VolumeCondition::ANY,
        advanced: AdvancedOrder::NONE,
        offset_leg2: String::new(),
        volume,
        min_volume: 0,
    }
}

fn task_price(quote: &tqsdk_domain::Quote, direction: Direction, passive: bool) -> Option<f64> {
    let price = if passive {
        if direction == Direction::BUY {
            quote.f64("bid_price1")
        } else {
            quote.f64("ask_price1")
        }
    } else if direction == Direction::BUY {
        quote.f64("ask_price1")
    } else {
        quote.f64("bid_price1")
    };
    price.filter(|value| value.is_finite() && *value > 0.0)
}

fn executable_price(quote: Option<&tqsdk_domain::Quote>, direction: Direction) -> Option<f64> {
    let quote = quote?;
    let first = if direction == Direction::BUY {
        quote.f64("ask_price1")
    } else {
        quote.f64("bid_price1")
    };
    [first, quote.f64("last_price"), quote.f64("pre_settlement")]
        .into_iter()
        .flatten()
        .find(|value| value.is_finite() && *value > 0.0)
}
