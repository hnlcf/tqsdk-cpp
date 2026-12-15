use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{SystemTime, UNIX_EPOCH};

use serde::Deserialize;
use serde_json::{Value, json};
use thiserror::Error;
use tqsdk_domain::TradePatch;
use tqsdk_domain::{Entity, Quote, Scalar};
use tqsdk_ipc::{
    AdvancedOrder, CancelOrderBody, CommandAckBody, CommandBody, Direction, InsertOrderBody,
    Offset, PriceType, ServiceRequest, TimeCondition, VolumeCondition,
};

use crate::actor::{ActorError, ActorHandle, TradingView};
use crate::risk::RiskOrder;
use crate::risk::RiskReservation;

#[derive(Debug, Error)]
pub enum TradeError {
    #[error("node actor is unavailable")]
    Actor(#[from] ActorError),
    #[error("bad request: {0}")]
    BadRequest(String),
}

#[derive(Debug, Clone, Deserialize, Default)]
pub struct SettlementConfirmRequest {
    #[serde(default)]
    pub trading_day: String,
}

#[derive(Clone, Deserialize, Default)]
pub struct BankBalanceRequest {
    #[serde(default)]
    pub bank_id: String,
    #[serde(default)]
    pub bank_branch_id: String,
    #[serde(default)]
    pub bank_account: String,
    #[serde(default)]
    pub bank_password: String,
    #[serde(default = "default_id_card_type")]
    pub id_card_type: String,
    #[serde(default)]
    pub id_card_no: String,
    #[serde(default)]
    pub customer_name: String,
    #[serde(default = "default_currency")]
    pub currency_id: String,
}

fn redacted_secret(value: &str) -> &'static str {
    if value.is_empty() { "" } else { "<redacted>" }
}

impl std::fmt::Debug for BankBalanceRequest {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("BankBalanceRequest")
            .field("bank_id", &self.bank_id)
            .field("bank_branch_id", &self.bank_branch_id)
            .field("bank_account", &self.bank_account)
            .field("bank_password", &redacted_secret(&self.bank_password))
            .field("id_card_type", &self.id_card_type)
            .field("id_card_no", &redacted_secret(&self.id_card_no))
            .field("customer_name", &self.customer_name)
            .field("currency_id", &self.currency_id)
            .finish()
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize)]
pub enum TransferDirection {
    #[serde(rename = "bank_to_future")]
    BankToFuture,
    #[serde(rename = "future_to_bank")]
    FutureToBank,
}

impl TransferDirection {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::BankToFuture => "bank_to_future",
            Self::FutureToBank => "future_to_bank",
        }
    }
}

#[derive(Clone, Deserialize)]
pub struct TransferRequest {
    pub direction: TransferDirection,
    #[serde(default)]
    pub bank_id: String,
    #[serde(default)]
    pub bank_branch_id: String,
    #[serde(default)]
    pub bank_account: String,
    #[serde(default)]
    pub bank_password: String,
    #[serde(default)]
    pub amount: f64,
    #[serde(default)]
    pub customer_name: String,
    #[serde(default = "default_id_card_type")]
    pub id_card_type: String,
    #[serde(default)]
    pub id_card_no: String,
    #[serde(default = "default_currency")]
    pub currency_id: String,
    #[serde(default)]
    pub idempotency_key: String,
}

impl std::fmt::Debug for TransferRequest {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("TransferRequest")
            .field("direction", &self.direction)
            .field("bank_id", &self.bank_id)
            .field("bank_branch_id", &self.bank_branch_id)
            .field("bank_account", &self.bank_account)
            .field("bank_password", &redacted_secret(&self.bank_password))
            .field("amount", &self.amount)
            .field("customer_name", &self.customer_name)
            .field("id_card_type", &self.id_card_type)
            .field("id_card_no", &redacted_secret(&self.id_card_no))
            .field("currency_id", &self.currency_id)
            .field("idempotency_key", &self.idempotency_key)
            .finish()
    }
}

fn default_id_card_type() -> String {
    "1".to_string()
}
fn default_currency() -> String {
    "CNY".to_string()
}

#[derive(Debug, Clone, Deserialize)]
pub struct InsertOrderRequest {
    #[serde(default)]
    pub instrument_id: String,
    #[serde(default)]
    pub exchange_id: String,
    #[serde(default)]
    pub direction: Direction,
    #[serde(default)]
    pub offset: Offset,
    #[serde(default)]
    pub price_type: PriceType,
    #[serde(default)]
    pub limit_price: Option<f64>,
    #[serde(default)]
    pub time_cond: TimeCondition,
    #[serde(default)]
    pub volume_cond: VolumeCondition,
    #[serde(default)]
    pub advanced: AdvancedOrder,
    #[serde(default)]
    pub offset_leg2: String,
    #[serde(default)]
    pub volume: u64,
    #[serde(default)]
    pub min_volume: u64,
}

impl Default for InsertOrderRequest {
    fn default() -> Self {
        Self {
            instrument_id: String::new(),
            exchange_id: String::new(),
            direction: Direction::BUY,
            offset: Offset::OPEN,
            price_type: PriceType::LIMIT,
            limit_price: None,
            time_cond: TimeCondition::GFD,
            volume_cond: VolumeCondition::ANY,
            advanced: AdvancedOrder::NONE,
            offset_leg2: String::new(),
            volume: 0,
            min_volume: 0,
        }
    }
}

impl InsertOrderRequest {
    fn body(&self) -> InsertOrderBody {
        InsertOrderBody {
            instrument_id: self.instrument_id.clone(),
            exchange_id: self.exchange_id.clone(),
            direction: self.direction,
            offset: self.offset,
            price_type: self.price_type,
            limit_price: self.limit_price.filter(|value| value.is_finite()),
            time_cond: self.time_cond,
            volume_cond: self.volume_cond,
            advanced: self.advanced,
            offset_leg2: self.offset_leg2.clone(),
            volume: self.volume,
            min_volume: self.min_volume,
        }
    }
}

#[derive(Debug, Clone, Deserialize, Default)]
pub struct FlattenRequest {
    #[serde(default)]
    pub symbol: String,
}

#[derive(Debug, Clone, Deserialize, Default)]
pub struct RollRequest {
    #[serde(default)]
    pub from_symbol: String,
    #[serde(default)]
    pub to_symbol: String,
    #[serde(default)]
    pub volume: u64,
}

#[derive(Debug, Clone, Deserialize, Default)]
pub struct ReverseRequest {
    #[serde(default)]
    pub symbol: String,
}

#[derive(Debug, Clone, Default)]
pub struct BatchResult {
    pub success: bool,
    pub order_ids: Vec<String>,
    pub errors: Vec<String>,
}

impl BatchResult {
    fn new() -> Self {
        Self {
            success: true,
            order_ids: Vec::new(),
            errors: Vec::new(),
        }
    }

    fn error(&mut self, message: impl Into<String>) {
        self.success = false;
        self.errors.push(message.into());
    }

    fn json(&self) -> Value {
        json!({
            "success": self.success,
            "order_ids": self.order_ids,
            "errors": self.errors,
        })
    }
}

#[derive(Clone)]
pub struct TradingService {
    actor: ActorHandle,
}

impl TradingService {
    pub fn new(actor: ActorHandle) -> Self {
        Self { actor }
    }

    pub fn next_order_id(&self) -> String {
        // Order ids must be unique across the HTTP trading service and every
        // per-account task manager; the gateway deduplicates commands by rid.
        // CTP also uses the rid directly as `OrderRef`, which must be a unique
        // numeric string (a non-numeric prefix collapses to duplicate refs at
        // some brokers/exchanges after the first order).
        static NEXT_ORDER: std::sync::OnceLock<AtomicU64> = std::sync::OnceLock::new();
        let counter = NEXT_ORDER.get_or_init(|| {
            let base = SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map(|duration| duration.as_secs())
                .unwrap_or(1);
            AtomicU64::new(base.max(1))
        });
        let seq = counter.fetch_add(1, Ordering::Relaxed) % 2_000_000_000;
        seq.max(1).to_string()
    }

    fn next_service_id() -> u64 {
        static NEXT_SERVICE: AtomicU64 = AtomicU64::new(1);
        NEXT_SERVICE.fetch_add(1, Ordering::Relaxed)
    }

    pub async fn insert(&self, request: InsertOrderRequest) -> Result<Value, TradeError> {
        let order_id = self.next_order_id();
        let view = self
            .actor
            .trading_view(vec![request.instrument_id.clone()])
            .await?;
        let risk_order = RiskOrder {
            instrument_id: request.instrument_id.clone(),
            offset: request.offset,
            volume: request.volume,
        };
        let reservation = match self.actor.risk_reserve(risk_order).await? {
            Ok(reservation) => reservation,
            Err(error) => {
                self.fail_order_message(&order_id, &request, &error).await?;
                return Ok(json!({
                    "success": false,
                    "order_id": order_id,
                    "error": error,
                }));
            }
        };
        let effective = match normalize_order(&request, &view) {
            Ok(effective) => effective,
            Err(message) => {
                self.release_reservation(reservation).await?;
                self.fail_order_message(&order_id, &request, &message)
                    .await?;
                return Ok(json!({
                    "success": false,
                    "order_id": order_id,
                    "error": message,
                }));
            }
        };
        if let Err(error) = self
            .actor
            .apply_trade(local_order_patch(&order_id, &effective, false, ""), false)
            .await
        {
            self.release_reservation(reservation).await?;
            return Err(error.into());
        }

        let body = CommandBody::InsertOrder {
            rid: order_id.clone(),
            insert: effective.body(),
        };
        match self.actor.ipc().command(body).await {
            Ok(ack) => {
                if ack.success {
                    self.commit_reservation(reservation).await?;
                } else {
                    self.release_reservation(reservation).await?;
                    self.fail_order(&order_id, &effective, &ack).await?;
                }
                Ok(insert_result(&ack, &order_id))
            }
            Err(error) => {
                self.release_reservation(reservation).await?;
                let message = format!("trading gateway error: {error}");
                self.fail_order_message(&order_id, &effective, &message)
                    .await?;
                Ok(json!({
                    "success": false,
                    "order_id": order_id,
                    "error": message,
                }))
            }
        }
    }

    async fn commit_reservation(
        &self,
        reservation: Option<RiskReservation>,
    ) -> Result<(), TradeError> {
        if let Some(reservation) = reservation {
            self.actor.risk_commit(reservation).await?;
        }
        Ok(())
    }

    async fn release_reservation(
        &self,
        reservation: Option<RiskReservation>,
    ) -> Result<(), TradeError> {
        if let Some(reservation) = reservation {
            self.actor.risk_release(reservation).await?;
        }
        Ok(())
    }

    async fn fail_order(
        &self,
        order_id: &str,
        request: &InsertOrderRequest,
        ack: &CommandAckBody,
    ) -> Result<(), TradeError> {
        self.fail_order_message(order_id, request, &ack.error_msg)
            .await
    }

    async fn fail_order_message(
        &self,
        order_id: &str,
        request: &InsertOrderRequest,
        message: &str,
    ) -> Result<(), TradeError> {
        self.actor
            .apply_trade(local_order_patch(order_id, request, true, message), false)
            .await?;
        Ok(())
    }

    pub async fn cancel(&self, order_id: String) -> Result<Value, TradeError> {
        let body = CommandBody::CancelOrder {
            rid: order_id.clone(),
            cancel: CancelOrderBody {
                order_id: order_id.clone(),
                exchange_order_id: String::new(),
            },
        };
        match self.actor.ipc().command(body).await {
            Ok(ack) => Ok(cancel_result(&ack, &order_id)),
            Err(error) => Ok(json!({
                "success": false,
                "order_id": order_id,
                "error": format!("trading gateway error: {error}"),
            })),
        }
    }

    pub async fn service(&self, method: &str, params: Value) -> Result<Value, String> {
        let rid = Self::next_service_id();
        let response = self
            .actor
            .ipc()
            .service(ServiceRequest {
                rid,
                service: "ctp_account".to_string(),
                method: method.to_string(),
                params,
            })
            .await
            .map_err(|error| format!("trading service error: {error}"))?;
        if response.ok {
            Ok(response.result)
        } else if response.error.is_empty() {
            Err("CTP account service failed".to_string())
        } else {
            Err(response.error)
        }
    }

    pub async fn pre_insert(&self, request: InsertOrderRequest) -> Result<Value, TradeError> {
        let view = self
            .actor
            .trading_view(vec![request.instrument_id.clone()])
            .await?;
        Ok(pre_insert_check(&view, &request))
    }

    pub async fn cancel_all(&self) -> Result<Value, TradeError> {
        let view = self.actor.trading_view(Vec::new()).await?;
        let ids: Vec<String> = view
            .orders
            .iter()
            .filter(|(_, order)| is_alive(order))
            .map(|(id, _)| id.clone())
            .collect();
        let mut result = BatchResult::new();
        for id in ids {
            match self.cancel(id.clone()).await? {
                value if value["success"].as_bool().unwrap_or(false) => {
                    result.order_ids.push(id);
                }
                value => result.error(format!(
                    "{id}: {}",
                    value["error"].as_str().unwrap_or("cancel rejected")
                )),
            }
        }
        Ok(json!([result.json()]))
    }

    pub async fn flatten(&self, request: FlattenRequest) -> Result<Value, TradeError> {
        let view = self.actor.trading_view(Vec::new()).await?;
        let symbols: Vec<String> = view
            .positions
            .iter()
            .filter(|(symbol, position)| {
                (request.symbol.is_empty() || **symbol == request.symbol)
                    && (position.get_u64("volume_long").unwrap_or(0) > 0
                        || position.get_u64("volume_short").unwrap_or(0) > 0)
            })
            .map(|(symbol, _)| symbol.clone())
            .collect();
        let mut result = BatchResult::new();
        let mut matching: Vec<String> = view
            .orders
            .iter()
            .filter(|(_, order)| {
                is_alive(order)
                    && (request.symbol.is_empty()
                        || order.get_str("instrument_id").unwrap_or("") == request.symbol)
            })
            .map(|(id, _)| id.clone())
            .collect();
        matching.sort();
        for id in matching {
            if let Ok(value) = self.cancel(id.clone()).await
                && !value["success"].as_bool().unwrap_or(false)
            {
                result.error(format!("{id}: {}", value["error"].as_str().unwrap_or("")));
            }
        }

        let view = self.actor.trading_view(symbols.clone()).await?;
        for symbol in symbols {
            let Some(position) = view.positions.get(&symbol) else {
                continue;
            };
            let Some(quote) = view.quotes.get(&symbol) else {
                result.error(format!("{symbol}: quote/position unavailable"));
                continue;
            };
            let long = position.get_u64("volume_long").unwrap_or(0);
            let short = position.get_u64("volume_short").unwrap_or(0);
            if long > 0 {
                self.batch_insert(
                    &mut result,
                    make_order(&symbol, Direction::SELL, Offset::CLOSE, long, quote),
                )
                .await?;
            }
            if short > 0 {
                self.batch_insert(
                    &mut result,
                    make_order(&symbol, Direction::BUY, Offset::CLOSE, short, quote),
                )
                .await?;
            }
        }
        Ok(json!([result.json()]))
    }

    pub async fn roll(&self, request: RollRequest) -> Result<Value, TradeError> {
        let mut result = BatchResult::new();
        let symbols = vec![request.from_symbol.clone(), request.to_symbol.clone()];
        let view = self.actor.trading_view(symbols).await?;
        let Some(from_position) = view.positions.get(&request.from_symbol) else {
            result.error("source/destination quote or position unavailable");
            return Ok(json!([result.json()]));
        };
        let Some(from_quote) = view.quotes.get(&request.from_symbol) else {
            result.error("source/destination quote or position unavailable");
            return Ok(json!([result.json()]));
        };
        let Some(to_quote) = view.quotes.get(&request.to_symbol) else {
            result.error("source/destination quote or position unavailable");
            return Ok(json!([result.json()]));
        };
        let mut matching: Vec<String> = view
            .orders
            .iter()
            .filter(|(_, order)| {
                is_alive(order)
                    && (order.get_str("instrument_id").unwrap_or("") == request.from_symbol
                        || order.get_str("instrument_id").unwrap_or("") == request.to_symbol)
            })
            .map(|(id, _)| id.clone())
            .collect();
        matching.sort();
        for id in matching {
            if let Ok(value) = self.cancel(id.clone()).await
                && !value["success"].as_bool().unwrap_or(false)
            {
                result.error(format!("{id}: {}", value["error"].as_str().unwrap_or("")));
            }
        }

        let long = from_position.get_u64("volume_long").unwrap_or(0);
        let short = from_position.get_u64("volume_short").unwrap_or(0);
        if long > 0 && short > 0 {
            result.error("rollover requires a single-direction source position");
            return Ok(json!([result.json()]));
        }
        let available = if long > 0 { long } else { short };
        let volume = if request.volume == 0 {
            available
        } else {
            request.volume.min(available)
        };
        if volume == 0 {
            result.error("source position is empty");
            return Ok(json!([result.json()]));
        }
        let (close_direction, open_direction) = if long > 0 {
            (Direction::SELL, Direction::BUY)
        } else {
            (Direction::BUY, Direction::SELL)
        };
        self.batch_insert(
            &mut result,
            make_order(
                &request.from_symbol,
                close_direction,
                Offset::CLOSE,
                volume,
                from_quote,
            ),
        )
        .await?;
        self.batch_insert(
            &mut result,
            make_order(
                &request.to_symbol,
                open_direction,
                Offset::OPEN,
                volume,
                to_quote,
            ),
        )
        .await?;
        Ok(json!([result.json()]))
    }

    pub async fn reverse(&self, request: ReverseRequest) -> Result<Value, TradeError> {
        let mut result = BatchResult::new();
        let view = self
            .actor
            .trading_view(vec![request.symbol.clone()])
            .await?;
        let Some(position) = view.positions.get(&request.symbol) else {
            result.error("quote/position unavailable");
            return Ok(json!([result.json()]));
        };
        let Some(quote) = view.quotes.get(&request.symbol) else {
            result.error("quote/position unavailable");
            return Ok(json!([result.json()]));
        };
        let mut matching: Vec<String> = view
            .orders
            .iter()
            .filter(|(_, order)| {
                is_alive(order) && order.get_str("instrument_id").unwrap_or("") == request.symbol
            })
            .map(|(id, _)| id.clone())
            .collect();
        matching.sort();
        for id in matching {
            if let Ok(value) = self.cancel(id.clone()).await
                && !value["success"].as_bool().unwrap_or(false)
            {
                result.error(format!("{id}: {}", value["error"].as_str().unwrap_or("")));
            }
        }

        let long = position.get_u64("volume_long").unwrap_or(0);
        let short = position.get_u64("volume_short").unwrap_or(0);
        if long > 0 && short > 0 {
            result.error("reverse requires a single-direction position");
            return Ok(json!([result.json()]));
        }
        let volume = if long > 0 { long } else { short };
        if volume == 0 {
            result.error("position is empty");
            return Ok(json!([result.json()]));
        }
        let direction = if long > 0 {
            Direction::SELL
        } else {
            Direction::BUY
        };
        self.batch_insert(
            &mut result,
            make_order(&request.symbol, direction, Offset::CLOSE, volume, quote),
        )
        .await?;
        self.batch_insert(
            &mut result,
            make_order(&request.symbol, direction, Offset::OPEN, volume, quote),
        )
        .await?;
        Ok(json!([result.json()]))
    }

    async fn batch_insert(
        &self,
        result: &mut BatchResult,
        request: InsertOrderRequest,
    ) -> Result<(), TradeError> {
        match self.insert(request).await {
            Ok(value) if value["success"].as_bool().unwrap_or(false) => {
                if let Some(id) = value["order_id"].as_str() {
                    result.order_ids.push(id.to_string());
                }
            }
            Ok(value) => result.error(value["error"].as_str().unwrap_or("order rejected")),
            Err(error) => result.error(error.to_string()),
        }
        Ok(())
    }
}

fn normalize_order(
    request: &InsertOrderRequest,
    view: &TradingView,
) -> Result<InsertOrderRequest, String> {
    let mut effective = request.clone();
    if effective.advanced == AdvancedOrder::FAK {
        effective.time_cond = TimeCondition::IOC;
        effective.volume_cond = VolumeCondition::ANY;
    } else if effective.advanced == AdvancedOrder::FOK {
        effective.time_cond = TimeCondition::IOC;
        effective.volume_cond = VolumeCondition::ALL;
    } else if effective.price_type != PriceType::LIMIT && effective.time_cond == TimeCondition::GFD
    {
        effective.time_cond = TimeCondition::IOC;
    }

    let exchange = if effective.exchange_id.is_empty() {
        effective
            .instrument_id
            .split('.')
            .next()
            .unwrap_or("")
            .to_string()
    } else {
        effective.exchange_id.clone()
    };
    let needs_conversion = effective.price_type == PriceType::BEST
        || ((exchange == "SHFE" || exchange == "INE") && effective.price_type == PriceType::ANY);
    if !needs_conversion {
        return Ok(effective);
    }
    let quote = view.quotes.get(&effective.instrument_id);
    let Some(quote) = quote else {
        return Err(format!(
            "{exchange} {}",
            if effective.price_type == PriceType::ANY {
                "市价单缺少行情快照"
            } else {
                "对价单缺少行情快照"
            }
        ));
    };
    let price = if effective.price_type == PriceType::ANY {
        if effective.direction == Direction::BUY {
            quote.f64("upper_limit")
        } else {
            quote.f64("lower_limit")
        }
    } else if effective.direction == Direction::BUY {
        quote.f64("ask_price1")
    } else {
        quote.f64("bid_price1")
    };
    let Some(price) = price.filter(|price| price.is_finite() && *price > 0.0) else {
        return Err(format!(
            "{exchange} {}",
            if effective.price_type == PriceType::ANY {
                "市价单缺少有效停板价"
            } else {
                "对价单缺少有效买一/卖一价"
            }
        ));
    };
    effective.price_type = PriceType::LIMIT;
    effective.limit_price = Some(price);
    effective.time_cond = TimeCondition::IOC;
    Ok(effective)
}

fn insert_result(ack: &CommandAckBody, fallback_id: &str) -> Value {
    json!({
        "success": ack.success,
        "order_id": if ack.order_id.is_empty() { fallback_id } else { ack.order_id.as_str() },
        "error": ack.error_msg,
    })
}

fn cancel_result(ack: &CommandAckBody, fallback_id: &str) -> Value {
    json!({
        "success": ack.success,
        "order_id": if ack.order_id.is_empty() { fallback_id } else { ack.order_id.as_str() },
        "error": ack.error_msg,
    })
}

fn is_alive(order: &Entity) -> bool {
    !matches!(order.get("is_dead"), Some(Scalar::Bool(true)))
        && order.get_str("status") == Some("ALIVE")
}

fn local_order_patch(
    order_id: &str,
    request: &InsertOrderRequest,
    failed: bool,
    error: &str,
) -> TradePatch {
    let status = if failed { "FINISHED" } else { "ALIVE" };
    let last_msg = if failed { error } else { "" };
    TradePatch::from_value(&json!({
        "trade": {
            "": {
                "user": {
                    "orders": {
                        (order_id): {
                            "order_id": order_id,
                            "instrument_id": request.instrument_id,
                            "exchange_id": request.exchange_id,
                            "direction": request.direction,
                            "offset": request.offset,
                            "price_type": request.price_type,
                            "limit_price": request.limit_price.filter(|value| value.is_finite()),
                            "time_cond": request.time_cond,
                            "volume_cond": request.volume_cond,
                            "advanced": request.advanced,
                            "offset_leg2": request.offset_leg2,
                            "volume_orign": request.volume,
                            "volume_left": request.volume,
                            "min_volume": request.min_volume,
                            "status": status,
                            "is_error": failed,
                            "is_dead": failed,
                            "last_msg": last_msg,
                        }
                    }
                }
            }
        }
    }))
}

fn make_order(
    symbol: &str,
    direction: Direction,
    offset: Offset,
    volume: u64,
    quote: &Quote,
) -> InsertOrderRequest {
    let price = executable_price(quote, direction);
    InsertOrderRequest {
        instrument_id: symbol.to_string(),
        exchange_id: symbol.split('.').next().unwrap_or("").to_string(),
        direction,
        offset,
        price_type: PriceType::LIMIT,
        limit_price: price,
        time_cond: TimeCondition::GFD,
        volume_cond: VolumeCondition::ANY,
        advanced: AdvancedOrder::NONE,
        offset_leg2: String::new(),
        volume,
        min_volume: 0,
    }
}

fn executable_price(quote: &Quote, direction: Direction) -> Option<f64> {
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

fn finite_positive(value: f64) -> bool {
    value.is_finite() && value > 0.0
}

fn number_or_null(value: f64) -> Value {
    if value.is_finite() {
        json!(value)
    } else {
        Value::Null
    }
}

fn pre_insert_check(view: &TradingView, request: &InsertOrderRequest) -> Value {
    let available = view.account.get_f64("available").unwrap_or(f64::NAN);
    let Some(quote) = view.quotes.get(&request.instrument_id) else {
        return pre_insert_json(
            false,
            "quote not available",
            0.0,
            0.0,
            0.0,
            0.0,
            available,
            0,
        );
    };
    if request.volume == 0 {
        return pre_insert_json(
            false,
            "volume must be positive",
            0.0,
            0.0,
            0.0,
            0.0,
            available,
            0,
        );
    }
    let mut price = request.limit_price.unwrap_or(f64::NAN);
    if !finite_positive(price) {
        price = executable_price(quote, request.direction).unwrap_or(f64::NAN);
    }
    if !finite_positive(price) {
        return pre_insert_json(
            false,
            "price not available",
            0.0,
            0.0,
            0.0,
            0.0,
            available,
            0,
        );
    }
    let mut margin_per_lot = quote.f64("margin").unwrap_or(f64::NAN);
    if !finite_positive(margin_per_lot) {
        let mut multiplier = quote.u64("volume_multiple") as f64;
        if !finite_positive(multiplier) {
            multiplier = 1.0;
        }
        margin_per_lot = price * multiplier * 0.1;
    }
    let mut commission_per_lot = quote.f64("commission").unwrap_or(f64::NAN);
    if !commission_per_lot.is_finite() || commission_per_lot < 0.0 {
        commission_per_lot = 0.0;
    }
    let margin = margin_per_lot * request.volume as f64;
    let commission = commission_per_lot * request.volume as f64;
    let mut max_volume = 0;
    if request.offset == Offset::OPEN {
        let capacity = margin_per_lot + commission_per_lot;
        if capacity > 0.0 && available.is_finite() {
            max_volume = ((available.max(0.0) / capacity).floor()).max(0.0) as u64;
        }
        if available.is_finite() && available < margin + commission {
            return pre_insert_json(
                false,
                "insufficient available funds",
                price,
                margin_per_lot,
                margin,
                commission,
                available,
                max_volume,
            );
        }
    } else {
        let position = view.positions.get(&request.instrument_id);
        let long = position.and_then(|p| p.get_u64("volume_long")).unwrap_or(0);
        let short = position
            .and_then(|p| p.get_u64("volume_short"))
            .unwrap_or(0);
        let usable = if request.direction == Direction::SELL {
            long
        } else {
            short
        };
        if request.offset == Offset::CLOSETODAY && position.is_some() {
            let today = if request.direction == Direction::SELL {
                position
                    .and_then(|p| p.get_u64("volume_long_today"))
                    .unwrap_or(0)
            } else {
                position
                    .and_then(|p| p.get_u64("volume_short_today"))
                    .unwrap_or(0)
            };
            if usable < request.volume || today < request.volume {
                return pre_insert_json(
                    false,
                    "insufficient today position",
                    price,
                    margin_per_lot,
                    margin,
                    commission,
                    available,
                    usable,
                );
            }
        } else if request.offset == Offset::CLOSEYESTERDAY && position.is_some() {
            let his = if request.direction == Direction::SELL {
                position
                    .and_then(|p| p.get_u64("volume_long_his"))
                    .unwrap_or(0)
            } else {
                position
                    .and_then(|p| p.get_u64("volume_short_his"))
                    .unwrap_or(0)
            };
            if usable < request.volume || his < request.volume {
                return pre_insert_json(
                    false,
                    "insufficient historical position",
                    price,
                    margin_per_lot,
                    margin,
                    commission,
                    available,
                    usable,
                );
            }
        } else if usable < request.volume {
            return pre_insert_json(
                false,
                "insufficient position",
                price,
                margin_per_lot,
                margin,
                commission,
                available,
                usable,
            );
        }
        max_volume = usable;
    }
    if available.is_finite() && request.offset == Offset::OPEN && available < margin + commission {
        return pre_insert_json(
            false,
            "insufficient available funds",
            price,
            margin_per_lot,
            margin,
            commission,
            available,
            max_volume,
        );
    }
    pre_insert_json(
        true,
        "",
        price,
        margin_per_lot,
        margin,
        commission,
        available,
        max_volume,
    )
}

#[allow(clippy::too_many_arguments)]
fn pre_insert_json(
    ok: bool,
    error: &str,
    price: f64,
    margin_per_lot: f64,
    margin: f64,
    commission: f64,
    available: f64,
    max_volume: u64,
) -> Value {
    json!({
        "ok": ok,
        "error": error,
        "price": number_or_null(price),
        "margin_per_lot": number_or_null(margin_per_lot),
        "margin": number_or_null(margin),
        "commission": number_or_null(commission),
        "available": number_or_null(available),
        "max_volume": max_volume,
    })
}
