#pragma once

#include "tqsdk/base/pch.h"

#include "tqsdk/base/gateway/market_data_gateway.h"
#include "tqsdk/node/data/data_manager.h"
#include "tqsdk/node/data/diff_merge_engine.h"
#include "tqsdk/node/data/history_router.h"
#include "tqsdk/node/data/kline_store.h"
#include "tqsdk/node/data/tick_fanout.h"

#include <atomic>
#include <functional>
#include <set>
#include <unordered_map>

namespace tqsdk {

/// 实时行情会话：拥有行情网关、订阅状态、行情数据合并和 K 线缓存。
///
/// TqApi 只保留交易编排和用户门面；行情消费、tick 固化、历史补页和订阅
/// 引用计数都在本类。回调 `on_update` 用于唤醒 TqApi 的 wait_update/任务。
class MarketDataSession {
public:
    using TickSink = std::function<void(const Tick&)>;

    MarketDataSession(asio::any_io_executor              ex,
                      std::unique_ptr<MarketDataGateway> md,
                      std::unique_ptr<HistoryRouter>     history_router,
                      std::shared_ptr<KlineStore>        kline_store,
                      DataManager&                       data,
                      DiffMergeEngine&                   merger,
                      std::function<void()>              on_update);

    ~MarketDataSession();

    MarketDataSession(const MarketDataSession&)            = delete;
    MarketDataSession& operator=(const MarketDataSession&) = delete;

    void start();
    void close();
    void flush_kline_store();

    bool has_gateway() const noexcept { return md_ != nullptr; }
    bool has_history_router() const noexcept { return history_router_ != nullptr; }
    bool md_ready() const noexcept;
    bool md_connected() const noexcept { return md_connected_.load(std::memory_order_relaxed); }

    nlohmann::json md_metrics() const;
    nlohmann::json history_router_metrics() const;
    nlohmann::json tick_fanout_metrics() const { return tick_fanout_.metrics(); }
    nlohmann::json kline_cache_status() const;

    // ---- 本地数据读取 ----
    Quote&       get_quote(std::string_view symbol);
    TickSeries*  get_tick_serial(std::string_view symbol, int view_width);
    KlineStream* get_kline(std::string_view symbol, int64_t duration_ns);
    KlineStream* get_kline_serial(std::string_view symbol, int64_t duration_ns, int view_width);

    asio::awaitable<KlineHistoryResult>
    kline_history(std::string symbol, int64_t duration_ns, int64_t before_ns, int limit);

    // ---- 显式订阅管理（serve 层引用计数聚合）----
    asio::awaitable<void> subscribe_quotes(std::vector<std::string> symbols);
    asio::awaitable<void> subscribe_kline(std::string symbol, int64_t duration_ns, int view_width);
    asio::awaitable<void> release(std::vector<std::string>                     symbols,
                                  std::vector<std::pair<std::string, int64_t>> klines);

    // ---- tick 回调 ----
    void set_tick_sink(TickSink sink);
    void add_tick_sink(TickSink sink);

private:
    asio::awaitable<void> md_loop();
    void                  hydrate_kline_cache(std::string_view symbol,
                                              int64_t          duration_ns,
                                              int              view_width,
                                              KlineStream&     stream);
    int  remote_kline_width(std::string_view symbol, int64_t duration_ns, int requested) const;
    void persist_changed_klines();
    void append_ticks_from_quotes();

    asio::any_io_executor ex_;
    // md_ 必须先于 history_router_ 声明/销毁：HistoryRouter 的回退指针指向 md_。
    std::unique_ptr<MarketDataGateway> md_;
    std::unique_ptr<HistoryRouter>     history_router_;
    std::shared_ptr<KlineStore>        kline_store_;
    DataManager&                       data_;
    DiffMergeEngine&                   merger_;
    std::function<void()>              on_update_;
    TickFanout                         tick_fanout_;

    std::atomic<bool> started_{false};
    std::atomic<bool> closed_{false};
    std::atomic<bool> md_ready_{false};
    std::atomic<bool> md_connected_{false};

    std::unordered_map<std::string, int>  cache_loaded_width_;
    std::unordered_map<std::string, bool> cache_fresh_;
    std::set<std::string>                 history_exhausted_;
};

} // namespace tqsdk
