#include "tqsdk/node/api/tq_trading_service.h"

#include "tqsdk/node/trading/order_normalizer.h"

namespace tqsdk {

asio::awaitable<Order*> TqTradingService::insert_order(const InsertOrderReq&  req,
                                            std::optional<OrderId> order_id) {
    // 1) 本地造占位单，返回其指针（生命周期到 close 前，发单 ack 前即可见）。
    std::string rid = order_id.value_or("");
    if (rid.empty()) {
        rid = next_order_id();
    }
    auto& o         = data_.orders.get_or_create(rid);
    o.order_id      = rid;
    o.instrument_id = req.instrument_id;
    o.exchange_id   = req.exchange_id;
    o.direction     = req.direction;
    o.offset        = req.offset;
    o.price_type    = req.price_type;
    o.limit_price   = req.limit_price;
    o.time_cond     = req.time_cond;
    o.volume_cond   = req.volume_cond;
    o.advanced      = req.advanced;
    o.offset_leg2   = req.offset_leg2;
    o.min_volume    = req.min_volume;
    o.volume_orign  = req.volume;
    o.volume_left   = req.volume;
    o.status        = OrderStatus::ALIVE;
    o.is_dead       = false;
    o.is_error      = false;

    // SHFE 不接受 CTP 的 AnyPrice/BestPrice：在 node 侧利用已合并的 quote
    // 转换成可报的限价单，避免柜台直接返回“报单字段/类型不支持”。
    const InsertOrderReq advanced_req = apply_advanced_order(req);
    if (auto risk_error = risk_.check_insert(advanced_req); risk_error.has_value()) {
        o.is_error = true;
        o.is_dead  = true;
        o.status   = OrderStatus::FINISHED;
        o.last_msg = *risk_error;
        o.changed_fields |= (uint64_t)OrderField::is_error | (uint64_t)OrderField::is_dead |
                            (uint64_t)OrderField::status | (uint64_t)OrderField::last_msg;
        co_return &o;
    }
    const bool   normalize_shfe = td_ != nullptr && td_->needs_shfe_price_normalization();
    const Quote* quote          = normalize_shfe ? data_.quotes.find(req.instrument_id) : nullptr;
    const OrderPriceNormalization normalized =
        normalize_shfe ? normalize_shfe_order_price(advanced_req, quote)
                       : OrderPriceNormalization{advanced_req, false, {}};
    if (!normalized.ok()) {
        o.is_error = true;
        o.is_dead  = true;
        o.status   = OrderStatus::FINISHED;
        o.last_msg = normalized.error;
        o.changed_fields |= (uint64_t)OrderField::is_error | (uint64_t)OrderField::is_dead |
                            (uint64_t)OrderField::status | (uint64_t)OrderField::last_msg;
        co_return &o;
    }
    const InsertOrderReq& effective = normalized.request;
    o.advanced                      = effective.advanced;
    if (normalized.converted) {
        o.price_type  = effective.price_type;
        o.limit_price = effective.limit_price;
        o.changed_fields |= (uint64_t)OrderField::price_type | (uint64_t)OrderField::limit_price;
    }
    if (o.time_cond != effective.time_cond) {
        o.time_cond = effective.time_cond;
        o.changed_fields |= (uint64_t)OrderField::time_cond;
    }
    if (o.volume_cond != effective.volume_cond) {
        o.volume_cond = effective.volume_cond;
        o.changed_fields |= (uint64_t)OrderField::volume_cond;
    }

    // 2) 发给网关（异步发命令，不等终态）。
    if (td_) {
        try {
            CommandAck ack = co_await td_->insert_order(effective, rid);
            if (ack.success) {
                risk_.on_insert(effective);
            } else {
                // 网关当场拒绝：本地立即标记为错误终态，无需再等 Diff。
                o.is_error = true;
                o.is_dead  = true;
                o.status   = OrderStatus::FINISHED;
                o.last_msg = ack.error_msg;
                o.changed_fields |= (uint64_t)OrderField::is_error | (uint64_t)OrderField::is_dead |
                                    (uint64_t)OrderField::status | (uint64_t)OrderField::last_msg;
            }
        } catch (const std::exception& e) {
            // IPC/ACK 超时或 transport 断开：不能把异常抛给 UI；本地订单必须
            // 进入明确的错误终态，后续重连对账再校正柜台侧状态。
            o.is_error = true;
            o.is_dead  = true;
            o.status   = OrderStatus::FINISHED;
            o.last_msg = std::string("trading gateway error: ") + e.what();
            o.changed_fields |= (uint64_t)OrderField::is_error | (uint64_t)OrderField::is_dead |
                                (uint64_t)OrderField::status | (uint64_t)OrderField::last_msg;
        }
    } else {
        // 无交易网关：无法发单，直接标记为错误终态。
        o.is_error = true;
        o.is_dead  = true;
        o.status   = OrderStatus::FINISHED;
        o.last_msg = "no trading gateway";
        o.changed_fields |= (uint64_t)OrderField::is_error | (uint64_t)OrderField::is_dead |
                            (uint64_t)OrderField::status | (uint64_t)OrderField::last_msg;
    }

    co_return &o;
}

asio::awaitable<CommandAck> TqTradingService::cancel_order(const CancelOrderReq& req) {
    if (auto risk_error = risk_.check_cancel(req); risk_error.has_value()) {
        co_return CommandAck{false, req.order_id, *risk_error};
    }
    if (!td_) {
        co_return CommandAck{
            .success = false, .order_id = req.order_id, .error_msg = "no trading gateway"};
    }
    try {
        co_return co_await td_->cancel_order(req);
    } catch (const std::exception& e) {
        co_return CommandAck{.success   = false,
                             .order_id  = req.order_id,
                             .error_msg = std::string("trading gateway error: ") + e.what()};
    }
}

} // namespace tqsdk

#include <cmath>

namespace tqsdk {

namespace {

bool finite_positive(double value) {
    return std::isfinite(value) && value > 0.0;
}

const Quote* quote_for(const TqTradingService& api, std::string_view symbol) {
    return api.data().quotes.find(std::string{symbol});
}

const Position* position_for(const TqTradingService& api, std::string_view symbol) {
    return api.data().positions.find(std::string{symbol});
}

double executable_price(const Quote& quote, Direction direction) {
    if (direction == Direction::BUY && finite_positive(quote.ask_price1)) {
        return quote.ask_price1;
    }
    if (direction == Direction::SELL && finite_positive(quote.bid_price1)) {
        return quote.bid_price1;
    }
    if (finite_positive(quote.last_price)) {
        return quote.last_price;
    }
    if (finite_positive(quote.pre_settlement)) {
        return quote.pre_settlement;
    }
    return kUnknownDouble;
}

InsertOrderReq make_order(const std::string& symbol,
                          Direction          direction,
                          Offset             offset,
                          double             price,
                          std::uint64_t      volume,
                          const Quote*       quote) {
    InsertOrderReq req;
    req.instrument_id = symbol;
    req.direction     = direction;
    req.offset        = offset;
    req.price_type    = PriceType::LIMIT;
    req.limit_price   = price;
    req.time_cond     = TimeCondition::GFD;
    req.volume_cond   = VolumeCondition::ANY;
    req.volume        = volume;
    if (quote != nullptr) {
        req.exchange_id = quote->instrument_id.substr(0, quote->instrument_id.find('.'));
    }
    return req;
}

std::uint64_t net_long(const Position* position) {
    return position == nullptr ? 0 : position->volume_long;
}

std::uint64_t net_short(const Position* position) {
    return position == nullptr ? 0 : position->volume_short;
}

template <typename Predicate>
asio::awaitable<void> cancel_matching_orders(TqTradingService&                   api,
                                             Predicate&&            predicate,
                                             BatchTradingResult&     result) {
    std::vector<OrderId> ids;
    for (const auto& [id, order] : api.data().orders) {
        if (!order.is_dead && order.status == OrderStatus::ALIVE && predicate(order)) {
            ids.push_back(id);
        }
    }
    for (const auto& id : ids) {
        auto ack = co_await api.cancel_order(CancelOrderReq{id, {}});
        if (!ack.success) {
            result.success = false;
            result.errors.push_back(fmt::format("{}: {}", id, ack.error_msg));
        }
    }
    co_return;
}

} // namespace

PreInsertCheck TqTradingService::pre_insert_order(const InsertOrderReq& req) const {
    PreInsertCheck check;
    check.available = data_.account.available;
    if (req.volume == 0) {
        check.error = "volume must be positive";
        return check;
    }
    const auto* quote = quote_for(*this, req.instrument_id);
    if (quote == nullptr) {
        check.error = "quote not available";
        return check;
    }

    double price = req.limit_price;
    if (!finite_positive(price)) {
        price = executable_price(*quote, req.direction);
    }
    if (!finite_positive(price)) {
        check.error = "price not available";
        return check;
    }

    double margin_per_lot = quote->margin;
    if (!finite_positive(margin_per_lot)) {
        double multiplier = static_cast<double>(quote->volume_multiple);
        if (!finite_positive(multiplier)) {
            multiplier = 1.0;
        }
        // Conservative fallback when the counter does not publish per-lot
        // margin. It is an estimate, not an exchange-guaranteed value.
        margin_per_lot = price * multiplier * 0.1;
    }
    double commission_per_lot = quote->commission;
    if (!std::isfinite(commission_per_lot) || commission_per_lot < 0.0) {
        commission_per_lot = 0.0;
    }

    check.price          = price;
    check.margin_per_lot = margin_per_lot;
    check.margin         = margin_per_lot * static_cast<double>(req.volume);
    check.commission     = commission_per_lot * static_cast<double>(req.volume);

    if (req.offset == Offset::OPEN) {
        const auto capacity = margin_per_lot + commission_per_lot;
        check.max_volume = capacity > 0.0 && std::isfinite(check.available)
                               ? static_cast<std::uint64_t>(
                                     std::floor(std::max(0.0, check.available) / capacity))
                               : 0;
        if (std::isfinite(check.available) && check.available < check.margin + check.commission) {
            check.error = "insufficient available funds";
            return check;
        }
    } else {
        const auto* position = position_for(*this, req.instrument_id);
        const auto  long_available  = net_long(position);
        const auto  short_available = net_short(position);
        const auto  usable = (req.direction == Direction::SELL) ? long_available : short_available;
        if (req.offset == Offset::CLOSETODAY && position != nullptr) {
            // Conservative local check; the gateway remains authoritative.
            const auto today = (req.direction == Direction::SELL) ? position->volume_long_today
                                                                  : position->volume_short_today;
            if (usable < req.volume || today < req.volume) {
                check.error = "insufficient today position";
                return check;
            }
        } else if (req.offset == Offset::CLOSEYESTERDAY && position != nullptr) {
            const auto his = (req.direction == Direction::SELL) ? position->volume_long_his
                                                               : position->volume_short_his;
            if (usable < req.volume || his < req.volume) {
                check.error = "insufficient historical position";
                return check;
            }
        } else if (usable < req.volume) {
            check.error = "insufficient position";
            return check;
        }
        check.max_volume = usable;
    }

    if (std::isfinite(check.available) && req.offset == Offset::OPEN &&
        check.available < check.margin + check.commission) {
        check.error = "insufficient available funds";
        return check;
    }
    check.ok = true;
    return check;
}

asio::awaitable<BatchTradingResult> TqTradingService::cancel_all_orders() {
    BatchTradingResult result;
    std::vector<OrderId> ids;
    ids.reserve(data_.orders.size());
    for (const auto& [id, order] : data_.orders) {
        if (!order.is_dead && order.status == OrderStatus::ALIVE) {
            ids.push_back(id);
        }
    }
    for (const auto& id : ids) {
        auto ack = co_await cancel_order(CancelOrderReq{id, {}});
        if (ack.success) {
            result.order_ids.push_back(id);
        } else {
            result.success = false;
            result.errors.push_back(fmt::format("{}: {}", id, ack.error_msg));
        }
    }
    co_return result;
}

asio::awaitable<BatchTradingResult> TqTradingService::flatten_positions(std::string symbol) {
    BatchTradingResult result;
    // One-click flatten must first remove live orders that could otherwise
    // fill against the closing orders. Only orders for the selected symbol
    // (or all symbols when empty) are touched.
    co_await cancel_matching_orders(
        *this,
        [&](const Order& order) { return symbol.empty() || order.instrument_id == symbol; },
        result);
    std::vector<std::string> symbols;
    for (const auto& [name, position] : data_.positions) {
        if ((!symbol.empty() && name != symbol) ||
            (position.volume_long == 0 && position.volume_short == 0)) {
            continue;
        }
        symbols.push_back(name);
    }
    for (const auto& name : symbols) {
        const auto* position = position_for(*this, name);
        const auto* quote    = quote_for(*this, name);
        if (position == nullptr || quote == nullptr) {
            result.success = false;
            result.errors.push_back(fmt::format("{}: quote/position unavailable", name));
            continue;
        }
        auto close = [&](Direction direction, Offset offset, std::uint64_t volume, double price)
            -> asio::awaitable<void> {
            if (volume == 0) {
                co_return;
            }
            auto* order = co_await insert_order(make_order(name, direction, offset, price, volume, quote));
            if (order != nullptr && !order->is_error) {
                result.order_ids.push_back(order->order_id);
            } else {
                result.success = false;
                result.errors.push_back(
                    fmt::format("{}: {}", name, order != nullptr ? order->last_msg : "order rejected"));
            }
        };
        if (position->volume_long > 0) {
            co_await close(Direction::SELL, Offset::CLOSE, position->volume_long,
                           executable_price(*quote, Direction::SELL));
        }
        if (position->volume_short > 0) {
            co_await close(Direction::BUY, Offset::CLOSE, position->volume_short,
                           executable_price(*quote, Direction::BUY));
        }
    }
    co_return result;
}

asio::awaitable<BatchTradingResult> TqTradingService::roll_position(const RollPositionRequest& req) {
    BatchTradingResult result;
    const auto* from_position = position_for(*this, req.from_symbol);
    const auto* from_quote    = quote_for(*this, req.from_symbol);
    const auto* to_quote      = quote_for(*this, req.to_symbol);
    if (from_position == nullptr || from_quote == nullptr || to_quote == nullptr) {
        result.success = false;
        result.errors.push_back("source/destination quote or position unavailable");
        co_return result;
    }
    co_await cancel_matching_orders(
        *this,
        [&](const Order& order) {
            return order.instrument_id == req.from_symbol || order.instrument_id == req.to_symbol;
        },
        result);
    if (from_position->volume_long > 0 && from_position->volume_short > 0) {
        result.success = false;
        result.errors.push_back("rollover requires a single-direction source position");
        co_return result;
    }
    const bool long_position = from_position->volume_long > 0;
    const auto available = long_position ? from_position->volume_long : from_position->volume_short;
    const auto volume = req.volume == 0 ? available : std::min(req.volume, available);
    if (volume == 0) {
        result.success = false;
        result.errors.push_back("source position is empty");
        co_return result;
    }
    const auto close_direction = long_position ? Direction::SELL : Direction::BUY;
    const auto open_direction  = long_position ? Direction::BUY : Direction::SELL;
    const auto close_price     = executable_price(*from_quote, close_direction);
    const auto open_price      = executable_price(*to_quote, open_direction);
    if (!finite_positive(close_price) || !finite_positive(open_price)) {
        result.success = false;
        result.errors.push_back("executable price unavailable");
        co_return result;
    }
    auto* close_order = co_await insert_order(make_order(req.from_symbol,
                                                         close_direction,
                                                         Offset::CLOSE,
                                                         close_price,
                                                         volume,
                                                         from_quote));
    auto* open_order  = co_await insert_order(make_order(req.to_symbol,
                                                         open_direction,
                                                         Offset::OPEN,
                                                         open_price,
                                                         volume,
                                                         to_quote));
    for (auto* order : {close_order, open_order}) {
        if (order != nullptr && !order->is_error) {
            result.order_ids.push_back(order->order_id);
        } else {
            result.success = false;
            result.errors.push_back(order != nullptr ? order->last_msg : "order rejected");
        }
    }
    co_return result;
}

asio::awaitable<BatchTradingResult> TqTradingService::reverse_position(const ReversePositionRequest& req) {
    BatchTradingResult result;
    // Cancel live orders first; otherwise a resting close/open order can
    // combine with the reversal pair and produce an unintended position.
    co_await cancel_matching_orders(
        *this, [&](const Order& order) { return order.instrument_id == req.symbol; }, result);
    const auto* position = position_for(*this, req.symbol);
    const auto* quote    = quote_for(*this, req.symbol);
    if (position == nullptr || quote == nullptr) {
        result.success = false;
        result.errors.push_back("quote/position unavailable");
        co_return result;
    }
    if (position->volume_long > 0 && position->volume_short > 0) {
        result.success = false;
        result.errors.push_back("reverse requires a single-direction position");
        co_return result;
    }
    const bool long_position = position->volume_long > 0;
    const auto volume = long_position ? position->volume_long : position->volume_short;
    if (volume == 0) {
        result.success = false;
        result.errors.push_back("position is empty");
        co_return result;
    }
    const auto close_direction = long_position ? Direction::SELL : Direction::BUY;
    const auto open_direction  = long_position ? Direction::SELL : Direction::BUY;
    const auto close_price     = executable_price(*quote, close_direction);
    const auto open_price      = executable_price(*quote, open_direction);
    if (!finite_positive(close_price) || !finite_positive(open_price)) {
        result.success = false;
        result.errors.push_back("executable price unavailable");
        co_return result;
    }
    auto* close_order = co_await insert_order(make_order(req.symbol,
                                                         close_direction,
                                                         Offset::CLOSE,
                                                         close_price,
                                                         volume,
                                                         quote));
    auto* open_order  = co_await insert_order(make_order(req.symbol,
                                                         open_direction,
                                                         Offset::OPEN,
                                                         open_price,
                                                         volume,
                                                         quote));
    for (auto* order : {close_order, open_order}) {
        if (order != nullptr && !order->is_error) {
            result.order_ids.push_back(order->order_id);
        } else {
            result.success = false;
            result.errors.push_back(order != nullptr ? order->last_msg : "order rejected");
        }
    }
    co_return result;
}

} // namespace tqsdk

namespace tqsdk {

TqTradingService::TqTradingService(TradingGateway* td, DataManager& data, RiskManager& risk)
    : td_(td),
      data_(data),
      risk_(risk),
      order_seq_(static_cast<uint64_t>(std::chrono::duration_cast<std::chrono::seconds>(
                                           std::chrono::system_clock::now().time_since_epoch())
                                           .count())) {}

std::string TqTradingService::next_order_id() {
    const uint64_t seq = order_seq_.fetch_add(1, std::memory_order_relaxed) % 2'000'000'000ULL;
    return fmt::format("r{}", seq);
}

} // namespace tqsdk
