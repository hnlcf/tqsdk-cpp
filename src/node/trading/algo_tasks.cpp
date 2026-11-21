#include "tqsdk/node/trading/algo_tasks.h"

#include "tqsdk/node/api/tqapi.h"

#include <boost/asio/co_spawn.hpp>
#include <boost/asio/detached.hpp>

namespace tqsdk {

namespace asio = boost::asio;

namespace {

using Clock = std::chrono::steady_clock;

bool valid_price(double price) {
    return std::isfinite(price) && price > 0.0;
}

std::optional<double> base_price(const Quote& quote, Direction direction, AlgoPriceMode mode) {
    const auto value = mode == AlgoPriceMode::PASSIVE
                           ? (direction == Direction::BUY ? quote.bid_price1 : quote.ask_price1)
                           : (direction == Direction::BUY ? quote.ask_price1 : quote.bid_price1);
    if (!valid_price(value)) {
        return std::nullopt;
    }
    return value;
}

double level_price(
    double base, Direction direction, double tick, std::uint32_t level, double offset_ticks) {
    const double sign = direction == Direction::BUY ? 1.0 : -1.0;
    // 正偏移更积极；档位越高越被动。
    return base + sign * offset_ticks * tick - sign * static_cast<double>(level) * tick;
}

std::uint64_t
checked_mul_div(std::uint64_t value, std::uint64_t numerator, std::uint64_t denominator) {
    if (denominator == 0) {
        return value;
    }
    const long double result =
        std::ceil(static_cast<long double>(value) * static_cast<long double>(numerator) /
                  static_cast<long double>(denominator));
    if (result <= 0) {
        return 0;
    }
    if (result >= static_cast<long double>(value)) {
        return value;
    }
    return static_cast<std::uint64_t>(result);
}

std::string describe_kind(AlgoKind kind) {
    switch (kind) {
    case AlgoKind::ICEBERG:
        return "冰山下单";
    case AlgoKind::ENHANCED_ICEBERG:
        return "高效冰山";
    case AlgoKind::TWAP:
        return "定时拆单";
    }
    return "算法任务";
}

} // namespace

std::string_view to_string(AlgoKind kind) noexcept {
    switch (kind) {
    case AlgoKind::ICEBERG:
        return "ICEBERG";
    case AlgoKind::ENHANCED_ICEBERG:
        return "ENHANCED_ICEBERG";
    case AlgoKind::TWAP:
        return "TWAP";
    }
    return "UNKNOWN";
}

std::string_view to_string(AlgoStatus status) noexcept {
    switch (status) {
    case AlgoStatus::RUNNING:
        return "RUNNING";
    case AlgoStatus::COMPLETED:
        return "COMPLETED";
    case AlgoStatus::CANCELLED:
        return "CANCELLED";
    case AlgoStatus::FAILED:
        return "FAILED";
    }
    return "UNKNOWN";
}

std::optional<AlgoKind> parse_algo_kind(std::string_view value) noexcept {
    if (value == "ICEBERG") {
        return AlgoKind::ICEBERG;
    }
    if (value == "ENHANCED_ICEBERG") {
        return AlgoKind::ENHANCED_ICEBERG;
    }
    if (value == "TWAP") {
        return AlgoKind::TWAP;
    }
    return std::nullopt;
}

std::optional<AlgoPriceMode> parse_algo_price_mode(std::string_view value) noexcept {
    if (value == "ACTIVE") {
        return AlgoPriceMode::ACTIVE;
    }
    if (value == "PASSIVE") {
        return AlgoPriceMode::PASSIVE;
    }
    return std::nullopt;
}

void to_json(nlohmann::json& j, const AlgoSnapshot& snapshot) {
    j = nlohmann::json{
        {"algo", to_string(snapshot.kind)},
        {"status", to_string(snapshot.status)},
        {"symbol", snapshot.symbol},
        {"direction", snapshot.direction},
        {"offset", snapshot.offset},
        {"target_volume", snapshot.target_volume},
        {"filled_volume", snapshot.filled_volume},
        {"children_sent", snapshot.children_sent},
        {"active_volume", snapshot.active_volume},
        {"active_children", snapshot.active_children},
        {"elapsed_ms", snapshot.elapsed_ms},
        {"message", snapshot.message},
    };
}

struct AlgoOrderTask::State {
    TqApi*           api = nullptr;
    AlgoOrderRequest request;

    std::atomic<bool>       stopped{false};
    std::atomic<bool>       pending{false};
    std::atomic<AlgoStatus> status{AlgoStatus::RUNNING};
    TqApi::UpdateHookId     hook_id = 0;

    mutable std::mutex mutex;
    std::uint64_t      filled_volume      = 0;
    std::uint64_t      children_sent      = 0;
    std::uint64_t      attempts           = 0;
    std::uint32_t      consecutive_errors = 0;
    std::string        message;

    struct Child {
        OrderId       order_id;
        std::uint64_t volume = 0;
        std::uint32_t level  = 0;
    };
    std::unordered_map<OrderId, Child> active_children;
    std::unordered_set<OrderId>        cancelling;

    Clock::time_point started;
    Clock::time_point next_slice;

    std::unique_ptr<asio::steady_timer> timer;
};

AlgoOrderTask::AlgoOrderTask(TqApi& api, AlgoOrderRequest request)
    : state_(std::make_shared<State>()) {
    if (request.symbol.empty() || request.volume == 0 || request.display_volume == 0) {
        throw std::invalid_argument("algorithm order requires symbol, volume and display_volume");
    }
    if (request.levels == 0 || request.levels > 8) {
        throw std::invalid_argument("algorithm order levels must be in 1..8");
    }
    if (request.kind == AlgoKind::TWAP) {
        if (request.duration.count() <= 0 || request.interval.count() <= 0 ||
            request.interval > request.duration) {
            throw std::invalid_argument("TWAP duration/interval is invalid");
        }
    }
    if (!std::isfinite(request.price_offset_ticks) ||
        std::abs(request.price_offset_ticks) > 1'000.0) {
        throw std::invalid_argument("algorithm order price offset is invalid");
    }
    if (request.max_children == 0) {
        throw std::invalid_argument("algorithm order max_children must be positive");
    }

    state_->api        = &api;
    state_->request    = std::move(request);
    state_->started    = Clock::now();
    state_->next_slice = state_->started + state_->request.interval;

    const auto weak = std::weak_ptr<State>(state_);
    state_->hook_id = api.add_update_hook([weak] {
        if (auto state = weak.lock()) {
            on_update(state);
        }
    });
    if (state_->hook_id == 0) {
        state_->stopped = true;
        state_->status  = AlgoStatus::FAILED;
        state_->message = "TqApi 已关闭，无法注册算法任务";
        return;
    }
    if (state_->request.kind == AlgoKind::TWAP) {
        state_->timer = std::make_unique<asio::steady_timer>(api.executor());
        arm_timer(state_);
    }
    api.notify_update();
}

AlgoOrderTask::~AlgoOrderTask() {
    cancel();
}

bool AlgoOrderTask::active() const {
    return !state_->stopped.load(std::memory_order_relaxed);
}

AlgoSnapshot AlgoOrderTask::snapshot() const {
    AlgoSnapshot result;
    result.kind          = state_->request.kind;
    result.status        = state_->status.load(std::memory_order_relaxed);
    result.symbol        = state_->request.symbol;
    result.direction     = state_->request.direction;
    result.offset        = state_->request.offset;
    result.target_volume = state_->request.volume;
    result.elapsed_ms =
        std::chrono::duration_cast<std::chrono::milliseconds>(Clock::now() - state_->started)
            .count();
    std::lock_guard lock(state_->mutex);
    result.filled_volume   = state_->filled_volume;
    result.children_sent   = state_->children_sent;
    result.active_children = static_cast<std::uint32_t>(state_->active_children.size());
    for (const auto& [id, child] : state_->active_children) {
        (void)id;
        result.active_volume += child.volume;
    }
    result.message = state_->message;
    return result;
}

void AlgoOrderTask::cancel() {
    if (state_->stopped.exchange(true)) {
        return;
    }
    const auto previous = state_->status.load(std::memory_order_relaxed);
    if (previous == AlgoStatus::RUNNING) {
        state_->status = AlgoStatus::CANCELLED;
    }
    if (state_->api) {
        state_->api->remove_update_hook(state_->hook_id);
    }
    if (state_->timer) {
        state_->timer->cancel();
    }
    std::vector<OrderId> ids;
    {
        std::lock_guard lock(state_->mutex);
        ids.reserve(state_->active_children.size());
        for (const auto& [id, child] : state_->active_children) {
            (void)child;
            ids.push_back(id);
        }
        state_->active_children.clear();
        state_->cancelling.clear();
        if (state_->message.empty()) {
            state_->message = "算法任务已撤销";
        }
    }
    for (const auto& id : ids) {
        asio::co_spawn(
            state_->api->executor(),
            [api = state_->api, id]() -> asio::awaitable<void> {
                co_await api->cancel_order(CancelOrderReq{id, {}});
            },
            asio::detached);
    }
}

void AlgoOrderTask::finish(const std::shared_ptr<State>& state,
                           AlgoStatus                    status,
                           std::string                   message) {
    if (!state || state->stopped.exchange(true)) {
        return;
    }
    state->status = status;
    if (state->api) {
        state->api->remove_update_hook(state->hook_id);
    }
    if (state->timer) {
        state->timer->cancel();
    }
    std::vector<OrderId> ids;
    {
        std::lock_guard lock(state->mutex);
        state->message = std::move(message);
        ids.reserve(state->active_children.size());
        for (const auto& [id, child] : state->active_children) {
            (void)child;
            ids.push_back(id);
        }
        state->active_children.clear();
        state->cancelling.clear();
    }
    for (const auto& id : ids) {
        asio::co_spawn(
            state->api->executor(),
            [api = state->api, id]() -> asio::awaitable<void> {
                co_await api->cancel_order(CancelOrderReq{id, {}});
            },
            asio::detached);
    }
}

void AlgoOrderTask::arm_timer(const std::shared_ptr<State>& state) {
    if (!state || !state->timer || state->stopped.load(std::memory_order_relaxed)) {
        return;
    }
    const auto interval = state->request.interval;
    state->timer->expires_after(interval);
    const auto weak = std::weak_ptr<State>(state);
    state->timer->async_wait([weak](const boost::system::error_code& ec) {
        if (ec) {
            return;
        }
        auto current = weak.lock();
        if (!current || current->stopped.load(std::memory_order_relaxed)) {
            return;
        }
        current->api->notify_update();
        arm_timer(current);
    });
}

void AlgoOrderTask::on_update(const std::shared_ptr<State>& state) {
    if (!state || state->stopped.load(std::memory_order_relaxed)) {
        return;
    }
    if (state->pending.exchange(true)) {
        return;
    }

    const bool submitting = [&]() -> bool {
        auto&      api = *state->api;
        const auto now = Clock::now();

        // 1. 回收终态子单，累计真实成交量。
        std::vector<OrderId> active_ids;
        {
            std::lock_guard lock(state->mutex);
            active_ids.reserve(state->active_children.size());
            for (const auto& [id, child] : state->active_children) {
                (void)child;
                active_ids.push_back(id);
            }
        }
        for (const auto& id : active_ids) {
            const auto* order = api.get_order(id);
            if (order != nullptr && !order->is_dead) {
                continue;
            }
            std::uint64_t filled = 0;
            bool          failed = false;
            std::string   error;
            if (order != nullptr) {
                filled = order->volume_orign >= order->volume_left
                             ? order->volume_orign - order->volume_left
                             : 0;
                failed = order->is_error;
                error  = order->last_msg;
            }
            std::lock_guard lock(state->mutex);
            state->filled_volume += filled;
            state->active_children.erase(id);
            state->cancelling.erase(id);
            if (failed) {
                ++state->consecutive_errors;
                state->message = error.empty() ? "子单被网关拒绝" : error;
            } else {
                state->consecutive_errors = 0;
            }
        }

        bool        completed = false;
        bool        failed    = false;
        std::string finish_message;
        {
            std::lock_guard lock(state->mutex);
            if (state->filled_volume >= state->request.volume) {
                completed      = true;
                finish_message = fmt::format("{}完成：成交 {}/{} 手",
                                             describe_kind(state->request.kind),
                                             state->filled_volume,
                                             state->request.volume);
            } else if (state->consecutive_errors >= 3) {
                failed = true;
                finish_message =
                    fmt::format("{}失败：{}", describe_kind(state->request.kind), state->message);
            }
        }
        if (completed) {
            finish(state, AlgoStatus::COMPLETED, std::move(finish_message));
            return false;
        }
        if (failed) {
            finish(state, AlgoStatus::FAILED, std::move(finish_message));
            return false;
        }

        if (state->request.kind == AlgoKind::TWAP) {
            const auto elapsed = now - state->started;
            if (elapsed >= state->request.duration) {
                std::uint64_t filled          = 0;
                std::uint32_t active_children = 0;
                {
                    std::lock_guard lock(state->mutex);
                    filled          = state->filled_volume;
                    active_children = static_cast<std::uint32_t>(state->active_children.size());
                }
                if (filled >= state->request.volume) {
                    finish(state,
                           AlgoStatus::COMPLETED,
                           fmt::format("{}完成：成交 {}/{} 手",
                                       describe_kind(state->request.kind),
                                       filled,
                                       state->request.volume));
                    return false;
                }
                // 最后一拍可能刚好在到期边界发出，给它一个 interval 的成交宽限；
                // 超时仍未成交则撤销剩余子单并标记失败。
                if (active_children == 0 ||
                    elapsed >= state->request.duration + state->request.interval) {
                    finish(state,
                           AlgoStatus::FAILED,
                           fmt::format("{}时间结束：成交 {}/{} 手",
                                       describe_kind(state->request.kind),
                                       filled,
                                       state->request.volume));
                    return false;
                }
                return false;
            }
        }

        const auto* quote = api.data().quotes.find(state->request.symbol);
        if (quote == nullptr) {
            return false;
        }
        const auto base = base_price(*quote, state->request.direction, state->request.price_mode);
        if (!base.has_value()) {
            return false;
        }
        const auto tick =
            std::isfinite(quote->price_tick) && quote->price_tick > 0 ? quote->price_tick : 1e-9;

        bool slice_due = true;
        if (state->request.kind == AlgoKind::TWAP) {
            std::lock_guard lock(state->mutex);
            slice_due = now >= state->next_slice;
        }

        if (slice_due) {
            for (const auto& id : active_ids) {
                const auto* order = api.get_order(id);
                if (order == nullptr || order->is_dead) {
                    continue;
                }
                std::uint32_t level = 0;
                {
                    std::lock_guard lock(state->mutex);
                    const auto      it = state->active_children.find(id);
                    if (it == state->active_children.end()) {
                        continue;
                    }
                    level = it->second.level;
                }
                const auto desired = level_price(*base,
                                                 state->request.direction,
                                                 tick,
                                                 level,
                                                 state->request.price_offset_ticks);
                if (!valid_price(desired) || std::abs(order->limit_price - desired) <= tick * 0.5) {
                    continue;
                }
                bool need_cancel = false;
                {
                    std::lock_guard lock(state->mutex);
                    need_cancel = state->cancelling.insert(id).second;
                }
                if (need_cancel) {
                    asio::co_spawn(
                        api.executor(),
                        [state, id]() -> asio::awaitable<void> {
                            const auto ack =
                                co_await state->api->cancel_order(CancelOrderReq{id, {}});
                            if (!ack.success) {
                                std::lock_guard lock(state->mutex);
                                state->cancelling.erase(id);
                            }
                        },
                        asio::detached);
                }
            }
        }
        {
            std::lock_guard lock(state->mutex);
            if (!state->cancelling.empty()) {
                return false;
            }
        }

        // 2. 计算剩余容量。活动子单按剩余手数占用额度，避免部分成交后超发。
        std::uint64_t active_remaining = 0;
        std::uint32_t active_count     = 0;
        {
            std::lock_guard lock(state->mutex);
            active_count = static_cast<std::uint32_t>(state->active_children.size());
            for (const auto& [id, child] : state->active_children) {
                const auto* order = api.get_order(id);
                if (order != nullptr && !order->is_dead) {
                    active_remaining += order->volume_left;
                    const auto it = state->active_children.find(id);
                    if (it != state->active_children.end()) {
                        it->second.volume = order->volume_left;
                    }
                } else {
                    active_remaining += child.volume;
                }
            }
        }
        std::uint64_t filled = 0;
        {
            std::lock_guard lock(state->mutex);
            filled = state->filled_volume;
        }
        const auto committed = filled + active_remaining;
        if (committed >= state->request.volume) {
            return false;
        }
        auto capacity = state->request.volume - committed;

        // 3. 按算法类型限制本笔手数。
        std::uint64_t send_volume = 0;
        std::uint32_t level       = 0;
        switch (state->request.kind) {
        case AlgoKind::ICEBERG:
            if (active_count >= 1) {
                return false;
            }
            send_volume = std::min<std::uint64_t>(state->request.display_volume, capacity);
            break;
        case AlgoKind::ENHANCED_ICEBERG: {
            if (active_count >= state->request.levels) {
                return false;
            }
            std::array<bool, 8> used{};
            {
                std::lock_guard lock(state->mutex);
                for (const auto& [id, child] : state->active_children) {
                    (void)id;
                    if (child.level < used.size()) {
                        used[child.level] = true;
                    }
                }
            }
            const auto free = std::find(used.begin(), used.begin() + state->request.levels, false);
            if (free == used.begin() + state->request.levels) {
                return false;
            }
            level       = static_cast<std::uint32_t>(std::distance(used.begin(), free));
            send_volume = std::min<std::uint64_t>(state->request.display_volume, capacity);
            break;
        }
        case AlgoKind::TWAP: {
            if (!slice_due) {
                return false;
            }
            const auto elapsed =
                std::chrono::duration_cast<std::chrono::milliseconds>(now - state->started).count();
            const auto duration = std::max<std::int64_t>(1, state->request.duration.count());
            // 目标进度看一眼“当前 + 一个间隔”，让最后一拍能覆盖总量。
            const auto lookahead     = elapsed + state->request.interval.count();
            const auto target_by_now = checked_mul_div(
                state->request.volume,
                static_cast<std::uint64_t>(std::clamp<std::int64_t>(lookahead, 0, duration)),
                static_cast<std::uint64_t>(duration));
            if (committed >= target_by_now) {
                std::lock_guard lock(state->mutex);
                state->next_slice += state->request.interval;
                if (state->next_slice <= now) {
                    state->next_slice = now + state->request.interval;
                }
                return false;
            }
            capacity    = std::min<std::uint64_t>(capacity, target_by_now - committed);
            send_volume = state->request.display_volume > 0
                              ? std::min<std::uint64_t>(state->request.display_volume, capacity)
                              : capacity;
            break;
        }
        }
        if (send_volume == 0) {
            return false;
        }

        bool too_many_attempts = false;
        {
            std::lock_guard lock(state->mutex);
            too_many_attempts = state->attempts >= state->request.max_children;
        }
        if (too_many_attempts) {
            finish(state,
                   AlgoStatus::FAILED,
                   fmt::format("{}失败：子单数量达到上限 {}",
                               describe_kind(state->request.kind),
                               state->request.max_children));
            return false;
        }
        const auto desired = level_price(
            *base, state->request.direction, tick, level, state->request.price_offset_ticks);
        if (!valid_price(desired)) {
            return false;
        }

        InsertOrderReq request;
        request.instrument_id = state->request.symbol;
        request.exchange_id   = state->request.symbol.substr(0, state->request.symbol.find('.'));
        request.direction     = state->request.direction;
        request.offset        = state->request.offset;
        request.price_type    = PriceType::LIMIT;
        request.limit_price   = desired;
        request.time_cond     = TimeCondition::GFD;
        request.volume        = send_volume;
        const auto rid        = api.next_order_id();

        {
            std::lock_guard lock(state->mutex);
            ++state->attempts;
            if (state->request.kind == AlgoKind::TWAP) {
                state->next_slice += state->request.interval;
                if (state->next_slice <= now) {
                    state->next_slice = now + state->request.interval;
                }
            }
        }

        asio::co_spawn(
            state->api->executor(),
            [state, request = std::move(request), rid, level]() mutable -> asio::awaitable<void> {
                try {
                    Order* order = co_await state->api->insert_order(request, rid);
                    if (order != nullptr) {
                        if (state->stopped.load(std::memory_order_relaxed)) {
                            co_await state->api->cancel_order(CancelOrderReq{order->order_id, {}});
                        } else {
                            std::lock_guard lock(state->mutex);
                            state->active_children.emplace(
                                order->order_id,
                                State::Child{order->order_id, order->volume_orign, level});
                            ++state->children_sent;
                            state->consecutive_errors = 0;
                        }
                    }
                } catch (const std::exception& e) {
                    std::lock_guard lock(state->mutex);
                    ++state->consecutive_errors;
                    state->message = fmt::format("子单提交失败：{}", e.what());
                    SPDLOG_WARN("[AlgoOrderTask] insert failed symbol={} error={}",
                                state->request.symbol,
                                e.what());
                } catch (...) {
                    std::lock_guard lock(state->mutex);
                    ++state->consecutive_errors;
                    state->message = "子单提交失败：未知错误";
                    SPDLOG_WARN("[AlgoOrderTask] insert failed symbol={} unknown error",
                                state->request.symbol);
                }
                state->pending.store(false, std::memory_order_release);
                state->api->notify_update();
            },
            asio::detached);
        return true;
    }();

    if (!submitting) {
        state->pending.store(false, std::memory_order_release);
    }
}

} // namespace tqsdk
