#include "tqsdk/node/api/tqapi.h"

#include "tqsdk/node/api/tq_trading_service.h"
#include "tqsdk/node/trading/order_normalizer.h"

#include "tqsdk/base/util/metrics.h"
#include "tqsdk/base/util/spawn_logged.h"

namespace tqsdk {

TqApi::TqApi(asio::any_io_executor              ex,
             std::unique_ptr<MarketDataGateway> md,
             std::unique_ptr<TradingGateway>    td,
             std::shared_ptr<KlineStore>        kline_store,
             std::unique_ptr<HistoryRouter>     history_router)
    : ex_(std::move(ex)),
      td_(std::move(td)),
      merger_(data_),
      update_signal_(ex_),
      trading_(std::make_unique<TqTradingService>(td_.get(), data_, risk_)) {
    md_session_ = std::make_unique<MarketDataSession>(ex_,
                                                      std::move(md),
                                                      std::move(history_router),
                                                      std::move(kline_store),
                                                      data_,
                                                      merger_,
                                                      [this] {
                                                          run_update_hooks();
                                                          update_signal_.notify();
                                                      });
}

TqApi::~TqApi() {
    try {
        close();
    } catch (const std::exception& e) {
        SPDLOG_ERROR("[TqApi] destructor close failed: {}", e.what());
    } catch (...) {
        SPDLOG_ERROR("[TqApi] destructor close failed: unknown exception");
    }
}

void TqApi::start() {
    if (started_) {
        return;
    }
    started_ = true;

    // 行情消费/订阅/历史缓存由独立 session 负责；TqApi 保留门面与交易编排。
    md_session_->start();
    co_spawn_logged(ex_, td_loop(), "TqApi.td_loop");
    if (td_) {
        co_spawn_logged(
            ex_,
            [](TradingGateway& td) -> asio::awaitable<void> { co_await td.start(); }(*td_),
            "TqApi.td_start");
    }
}

void TqApi::close() {
    if (closed_) {
        return;
    }
    closed_ = true;
    SPDLOG_TRACE("[TqApi] close begin (md={} td={})", md_session_->has_gateway(), td_ != nullptr);

    md_session_->close();
    if (td_) {
        td_->event_output().close();
        SPDLOG_TRACE("[TqApi] closed td output");
    }

    // 执行额外清理钩子（如远程网关共享的 IpcClient 连接）。
    for (auto& hook : close_hooks_) {
        if (hook) {
            SPDLOG_TRACE("[TqApi] run close hook");
            hook();
        }
    }
    close_hooks_.clear();
    update_hooks_.clear();
    md_session_->flush_kline_store();

    // 唤醒所有挂起的 wait_update：closed_ 置位后它们会返回 false。
    update_signal_.notify();
    SPDLOG_TRACE("[TqApi] close done");
}

void TqApi::add_close_hook(std::function<void()> hook) {
    if (closed_) {
        // 已关闭：立即执行，避免资源泄漏。
        if (hook) {
            hook();
        }
        return;
    }
    close_hooks_.push_back(std::move(hook));
}

TqApi::UpdateHookId TqApi::add_update_hook(std::function<void()> hook) {
    if (!hook || closed_.load(std::memory_order_relaxed)) {
        return 0;
    }
    const auto id = ++next_update_hook_id_;
    update_hooks_.emplace_back(id, std::move(hook));
    return id;
}

void TqApi::remove_update_hook(UpdateHookId id) {
    update_hooks_.erase(std::remove_if(update_hooks_.begin(),
                                       update_hooks_.end(),
                                       [id](const auto& item) { return item.first == id; }),
                        update_hooks_.end());
}

void TqApi::notify_update() {
    if (!closed_.load(std::memory_order_relaxed)) {
        update_signal_.notify();
    }
}

void TqApi::run_update_hooks() {
    // 复制一份，允许 hook 在执行中注销自己或其它任务。
    std::vector<std::function<void()>> hooks;
    hooks.reserve(update_hooks_.size());
    for (const auto& [_, hook] : update_hooks_) {
        hooks.push_back(hook);
    }
    for (auto& hook : hooks) {
        try {
            hook();
        } catch (const std::exception& e) {
            SPDLOG_ERROR("[TqApi] update hook failed: {}", e.what());
        } catch (...) {
            SPDLOG_ERROR("[TqApi] update hook failed: unknown exception");
        }
    }
}

bool TqApi::md_ready() const {
    return md_session_->md_ready();
}

bool TqApi::td_ready() const {
    if (!td_) {
        return true;
    }
    if (td_ready_.load(std::memory_order_relaxed)) {
        return true;
    }
    return !td_->requires_initial_trade_snapshot();
}

bool TqApi::ready() const {
    return started_.load(std::memory_order_relaxed) && !closed_.load(std::memory_order_relaxed) &&
           md_ready() && td_ready();
}

nlohmann::json TqApi::readiness_json() const {
    return nlohmann::json{
        {"ready", ready()},
        {"started", started_.load(std::memory_order_relaxed)},
        {"closed", closed_.load(std::memory_order_relaxed)},
        {"md",
         {{"present", md_session_->has_gateway()},
          {"ready", md_ready()},
          {"connected", md_session_->md_connected()}}},
        {"td",
         {{"present", td_ != nullptr},
          {"ready", td_ready()},
          {"connected", td_connected_.load(std::memory_order_relaxed)},
          {"phase",
           td_ != nullptr ? std::string(TradingCalendar::name(td_->session_phase())) : "unknown"},
          {"expected_disconnect",
           td_ != nullptr && TradingCalendar::is_expected_disconnect(td_->session_phase())}}},
    };
}

nlohmann::json TqApi::metrics_json() const {
    auto j = readiness_json();
    if (md_session_->has_gateway()) {
        j["md"]["metrics"] = md_session_->md_metrics();
    }
    if (md_session_->has_history_router()) {
        j["history_router"] = md_session_->history_router_metrics();
    }
    if (td_) {
        j["td"]["metrics"] = td_->metrics();
    }
    j["tick_fanout"] = md_session_->tick_fanout_metrics();
    j["kline_store"] = md_session_->kline_cache_status();
    j["process"]     = metrics::snapshot();
    if (gateway_metrics_provider_) {
        auto gateway = gateway_metrics_provider_();
        if (gateway.is_object() && !gateway.empty()) {
            j["gateway"] = std::move(gateway);
        }
    }
    return j;
}

void TqApi::set_gateway_metrics_provider(std::function<nlohmann::json()> provider) {
    gateway_metrics_provider_ = std::move(provider);
}

nlohmann::json TqApi::kline_cache_status() const {
    return md_session_->kline_cache_status();
}

asio::awaitable<void> TqApi::td_loop() {
    if (!td_) {
        co_return;
    }
    auto& ch = td_->event_output();
    while (true) {
        auto ev = co_await ch.async_receive();
        if (!ev) {
            break;
        }
        switch (ev->kind) {
        case TradeEvent::Kind::Diff:
            td_connected_.store(true, std::memory_order_relaxed);
            td_ready_.store(true, std::memory_order_relaxed);
            merger_.apply(ev->payload);
            run_update_hooks();
            update_signal_.notify();
            break;
        case TradeEvent::Kind::Snapshot:
            // 对账快照：先清空交易实体，再按完整 diff 建库，避免旧订单残留。
            data_.clear_trading();
            td_connected_.store(true, std::memory_order_relaxed);
            td_ready_.store(ev->ready, std::memory_order_relaxed);
            merger_.apply(ev->payload);
            update_signal_.notify();
            break;
        case TradeEvent::Kind::Ack:
            // 命令级回执：阶段 2 不单独触发 wait_update，
            // 真正的状态推进由后续 Diff 驱动。
            td_connected_.store(true, std::memory_order_relaxed);
            break;
        case TradeEvent::Kind::Disconnected:
            td_connected_.store(false, std::memory_order_relaxed);
            td_ready_.store(false, std::memory_order_relaxed);
            SPDLOG_WARN("[TqApi.td_loop] trading disconnected");
            break;
        case TradeEvent::Kind::Error:
            SPDLOG_ERROR("[TqApi.td_loop] td error: {}", ev->error_msg);
            break;
        }
    }
    SPDLOG_DEBUG("[TqApi.td_loop] exited");
    co_return;
}

// ---------- Tick 序列 ----------
void TqApi::set_tick_sink(TickSink sink) {
    md_session_->set_tick_sink(std::move(sink));
}

void TqApi::add_tick_sink(TickSink sink) {
    md_session_->add_tick_sink(std::move(sink));
}

TickSeries* TqApi::get_tick_serial(std::string_view symbol, int view_width) {
    return md_session_->get_tick_serial(symbol, view_width);
}

// ---------- wait_update ----------
asio::awaitable<bool> TqApi::wait_update() {
    if (closed_) {
        co_return false;
    }

    // 进入新一轮等待前清位：把"上一轮 wait_update 返回后用户已读过"的变化标记复位。
    // 这样在本次 wait_update 返回后，用户仍可通过 is_changing 看到本轮变化；
    // 直到下一次进入 wait_update 才被清除（语义 = "自上次 wait 以来"）。
    if (cleared_once_) {
        data_.clear_all_changes();
    }
    cleared_once_ = true;

    co_await update_signal_.wait();

    if (closed_) {
        // close() 也会 notify 来唤醒这里。
        co_return false;
    }

    run_update_hooks();

    // 此刻挂起期间到达的所有 diff 都已被 md/td loop apply 过，
    // changed_fields 即为"本轮变化"，无需在此清位，直接返回给用户查询。
    co_return true;
}

// ---------- 本地读 ----------
Quote& TqApi::get_quote(std::string_view symbol) {
    return md_session_->get_quote(symbol);
}

Order* TqApi::get_order(std::string_view order_id) {
    return data_.orders.find(std::string(order_id));
}

Account& TqApi::get_account() {
    return data_.account;
}

const Account& TqApi::get_account() const {
    return data_.account;
}

KlineStream* TqApi::get_kline(std::string_view symbol, int64_t duration_ns) {
    return md_session_->get_kline(symbol, duration_ns);
}

KlineStream* TqApi::get_kline_serial(std::string_view symbol, int64_t duration_ns, int view_width) {
    return md_session_->get_kline_serial(symbol, duration_ns, view_width);
}

asio::awaitable<KlineHistoryResult>
TqApi::kline_history(std::string symbol, int64_t duration_ns, int64_t before_ns, int limit) {
    co_return co_await md_session_->kline_history(std::move(symbol), duration_ns, before_ns, limit);
}

// ---------- 显式订阅管理（serve 层引用计数聚合）----------
asio::awaitable<void> TqApi::subscribe_quotes(std::vector<std::string> symbols) {
    co_await md_session_->subscribe_quotes(std::move(symbols));
}

asio::awaitable<void>
TqApi::subscribe_kline(std::string symbol, int64_t duration_ns, int view_width) {
    co_await md_session_->subscribe_kline(std::move(symbol), duration_ns, view_width);
}

asio::awaitable<void> TqApi::release(std::vector<std::string>                     symbols,
                                     std::vector<std::pair<std::string, int64_t>> klines) {
    co_await md_session_->release(std::move(symbols), std::move(klines));
}

bool TqApi::is_changing(const Quote& q, uint64_t field_bits) const noexcept {
    return (q.changed_fields & field_bits) != 0;
}

bool TqApi::is_changing(const Order& o, uint64_t field_bits) const noexcept {
    return (o.changed_fields & field_bits) != 0;
}

bool TqApi::is_changing(const Account& a, uint64_t field_bits) const noexcept {
    return (a.changed_fields & field_bits) != 0;
}

// ---------- 交易 ----------
std::string TqApi::next_order_id() {
    return trading_->next_order_id();
}

} // namespace tqsdk
