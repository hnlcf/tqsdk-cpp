#include "tqsdk/node/data/market_data_session.h"

#include "tqsdk/base/util/spawn_logged.h"

namespace tqsdk {

MarketDataSession::MarketDataSession(asio::any_io_executor              ex,
                                     std::unique_ptr<MarketDataGateway> md,
                                     std::unique_ptr<HistoryRouter>     history_router,
                                     std::shared_ptr<KlineStore>        kline_store,
                                     DataManager&                       data,
                                     DiffMergeEngine&                   merger,
                                     std::function<void()>              on_update)
    : ex_(std::move(ex)),
      md_(std::move(md)),
      history_router_(std::move(history_router)),
      kline_store_(std::move(kline_store)),
      data_(data),
      merger_(merger),
      on_update_(std::move(on_update)) {}

MarketDataSession::~MarketDataSession() {
    close();
}

void MarketDataSession::start() {
    if (started_ || closed_) {
        return;
    }
    started_ = true;
    if (md_) {
        co_spawn_logged(ex_, md_loop(), "MarketDataSession.md_loop");
        co_spawn_logged(
            ex_,
            [](MarketDataGateway& md) -> asio::awaitable<void> { co_await md.start(); }(*md_),
            "MarketDataSession.md_start");
    }
}

void MarketDataSession::close() {
    if (closed_) {
        return;
    }
    closed_ = true;
    if (md_) {
        md_->output().close();
    }
}

void MarketDataSession::flush_kline_store() {
    if (kline_store_) {
        kline_store_->flush();
    }
}

bool MarketDataSession::md_ready() const noexcept {
    return md_ ? md_ready_.load(std::memory_order_relaxed) : true;
}

nlohmann::json MarketDataSession::md_metrics() const {
    return md_ ? md_->metrics() : nlohmann::json::object();
}

nlohmann::json MarketDataSession::history_router_metrics() const {
    return history_router_ ? history_router_->metrics() : nlohmann::json::object();
}

nlohmann::json MarketDataSession::kline_cache_status() const {
    if (!kline_store_) {
        return nlohmann::json{{"enabled", false}};
    }
    return kline_store_->status_json();
}

void MarketDataSession::set_tick_sink(TickSink sink) {
    tick_fanout_.set(std::move(sink));
}

void MarketDataSession::add_tick_sink(TickSink sink) {
    tick_fanout_.add(std::move(sink));
}

Quote& MarketDataSession::get_quote(std::string_view symbol) {
    bool  created = false;
    auto& q       = data_.quotes.get_or_create(std::string(symbol), &created);
    if (created) {
        q.instrument_id = std::string(symbol);
    }
    // 仅在本地首次创建该 Quote 时发起订阅（幂等）。
    if (created && md_) {
        std::vector<std::string> syms{std::string(symbol)};
        co_spawn_logged(
            ex_,
            [](MarketDataGateway& md, std::vector<std::string> s) -> asio::awaitable<void> {
                co_await md.subscribe(s);
            }(*md_, std::move(syms)),
            "MarketDataSession.subscribe");
    }
    return q;
}

TickSeries* MarketDataSession::get_tick_serial(std::string_view symbol, int view_width) {
    if (view_width <= 0) {
        view_width = constants::kDefaultTickCapacity;
    }
    auto& series = data_.ticks.get_or_create(symbol, view_width);
    if (static_cast<int>(series.capacity) < view_width) {
        series.reset(static_cast<std::size_t>(view_width));
    }
    (void)get_quote(symbol);
    return &series;
}

KlineStream* MarketDataSession::get_kline(std::string_view symbol, int64_t duration_ns) {
    return data_.klines.find(symbol, duration_ns);
}

KlineStream*
MarketDataSession::get_kline_serial(std::string_view symbol, int64_t duration_ns, int view_width) {
    if (view_width <= 0) {
        view_width = 200;
    }
    bool         created = false;
    KlineStream& k =
        data_.klines.get_or_create(std::string(symbol), duration_ns, view_width, &created);
    if (static_cast<int>(k.capacity) < view_width) {
        k.capacity = static_cast<uint64_t>(view_width);
    }

    hydrate_kline_cache(symbol, duration_ns, view_width, k);

    if (created && md_) {
        std::string sym          = std::string(symbol);
        const int   remote_width = remote_kline_width(symbol, duration_ns, view_width);
        co_spawn_logged(
            ex_,
            [](MarketDataGateway& md, std::string s, int64_t dur, int w) -> asio::awaitable<void> {
                co_await md.subscribe_kline(s, dur, w);
            }(*md_, std::move(sym), duration_ns, remote_width),
            "MarketDataSession.subscribe_kline");
    }
    return &k;
}

void MarketDataSession::hydrate_kline_cache(std::string_view symbol,
                                            int64_t          duration_ns,
                                            int              view_width,
                                            KlineStream&     stream) {
    if (!kline_store_ || !kline_store_->ready() || view_width <= 0) {
        return;
    }

    const std::string key       = KlineRegistry::make_key(symbol, duration_ns);
    auto              loaded_it = cache_loaded_width_.find(key);
    if (loaded_it != cache_loaded_width_.end() && stream.cached_history &&
        loaded_it->second >= view_width) {
        return;
    }

    auto loaded = kline_store_->load_recent(std::string(symbol), duration_ns, view_width);
    cache_loaded_width_[key] = view_width;
    cache_fresh_[key] =
        kline_store_->is_fresh(loaded.meta) && static_cast<int>(loaded.bars.size()) >= view_width;
    if (loaded.bars.empty()) {
        return;
    }

    for (auto& incoming : loaded.bars) {
        auto pos =
            std::lower_bound(stream.bars.begin(),
                             stream.bars.end(),
                             incoming.datetime,
                             [](const KlineBar& item, TimeStamp dt) { return item.datetime < dt; });
        if (pos != stream.bars.end() && pos->datetime == incoming.datetime) {
            *pos = incoming;
        } else {
            stream.bars.insert(pos, incoming);
        }
    }
    while (static_cast<int>(stream.bars.size()) > stream.capacity) {
        stream.bars.pop_front();
    }
    stream.cached_history = true;
    stream.changed_fields |= KlineChangeDetail::Reset;
}

int MarketDataSession::remote_kline_width(std::string_view symbol,
                                          int64_t          duration_ns,
                                          int              requested) const {
    const std::string key = KlineRegistry::make_key(symbol, duration_ns);
    auto              fit = cache_fresh_.find(key);
    if (fit == cache_fresh_.end() || !fit->second) {
        return requested;
    }
    const int remote = std::min(requested, 2);
    SPDLOG_DEBUG("[MarketDataSession] kline cache {}|{}: remote view_width {} -> {}",
                 symbol,
                 duration_ns,
                 requested,
                 remote);
    return remote;
}

void MarketDataSession::persist_changed_klines() {
    if (!kline_store_ || !kline_store_->ready()) {
        return;
    }
    constexpr uint64_t kAnyChange =
        KlineChangeDetail::Reset | KlineChangeDetail::LastUpdated | KlineChangeDetail::Appended;
    for (auto& [_, stream] : data_.klines) {
        if ((stream.changed_fields & kAnyChange) == 0) {
            continue;
        }
        if (stream.changed_fields & KlineChangeDetail::Reset) {
            kline_store_->put_bars(stream.instrumnet_id,
                                   static_cast<int64_t>(stream.duration_ns),
                                   std::vector<KlineBar>(stream.bars.begin(), stream.bars.end()));
        } else if (!stream.bars.empty()) {
            kline_store_->put_bars(stream.instrumnet_id,
                                   static_cast<int64_t>(stream.duration_ns),
                                   std::vector<KlineBar>{stream.bars.back()});
        }
    }
}

void MarketDataSession::append_ticks_from_quotes() {
    for (auto& [symbol, series] : data_.ticks) {
        const auto* quote = data_.quotes.find(symbol);
        if (quote != nullptr && series.append_quote(*quote)) {
            if (const Tick* tick = series.data.back()) {
                tick_fanout_.emit(*tick);
            }
        }
    }
}

asio::awaitable<void> MarketDataSession::md_loop() {
    if (!md_) {
        co_return;
    }
    auto& ch = md_->output();
    while (true) {
        auto ev = co_await ch.async_receive();
        if (!ev) {
            break;
        }
        switch (ev->kind) {
        case MarketDataEvent::Kind::Diff:
        case MarketDataEvent::Kind::Kline:
            md_connected_.store(true, std::memory_order_relaxed);
            md_ready_.store(true, std::memory_order_relaxed);
            merger_.apply(ev->payload);
            append_ticks_from_quotes();
            persist_changed_klines();
            if (on_update_) {
                on_update_();
            }
            break;
        case MarketDataEvent::Kind::Disconnected:
            md_connected_.store(false, std::memory_order_relaxed);
            md_ready_.store(false, std::memory_order_relaxed);
            SPDLOG_WARN("[MarketDataSession.md_loop] market data disconnected");
            break;
        case MarketDataEvent::Kind::Error:
            SPDLOG_ERROR("[MarketDataSession.md_loop] md error: {}", ev->error_msg);
            break;
        }
    }
    SPDLOG_DEBUG("[MarketDataSession.md_loop] exited");
}

asio::awaitable<KlineHistoryResult> MarketDataSession::kline_history(std::string symbol,
                                                                     int64_t     duration_ns,
                                                                     int64_t     before_ns,
                                                                     int         limit) {
    if (symbol.empty() || duration_ns <= 0 || before_ns <= 0 || limit <= 0) {
        co_return std::unexpected(std::string("invalid kline history request"));
    }

    KlineHistoryPage  cached_page;
    bool              has_cached    = false;
    const std::string exhausted_key = KlineRegistry::make_key(symbol, duration_ns);
    const bool        exhausted     = history_exhausted_.contains(exhausted_key);
    if (kline_store_ && kline_store_->ready()) {
        auto cached = kline_store_->load_before(symbol, duration_ns, before_ns, limit);
        if (!cached.bars.empty()) {
            cached_page = KlineHistoryPage{std::move(cached.bars), cached.has_more, "cache"};
            has_cached  = true;
            if (cached_page.has_more) {
                co_return cached_page;
            }
        }
    }

    if (exhausted) {
        if (has_cached) {
            co_return cached_page;
        }
        co_return KlineHistoryPage{{}, false, "exhausted"};
    }

    std::expected<KlineHistoryPage, std::string> upstream =
        std::unexpected(std::string("market-data gateway is not configured"));
    if (history_router_) {
        // archive-first / fallback / 熔断由 HistoryRouter 统一负责。
        upstream =
            co_await history_router_->fetch_kline_history(symbol, duration_ns, before_ns, limit);
    } else if (md_) {
        upstream = co_await md_->fetch_kline_history(symbol, duration_ns, before_ns, limit);
    } else if (has_cached) {
        co_return cached_page;
    } else {
        co_return std::unexpected(std::string("market-data gateway is not configured"));
    }

    if (!upstream) {
        if (has_cached) {
            cached_page.has_more = false;
            co_return cached_page;
        }
        co_return std::unexpected(upstream.error());
    }

    if (!upstream->has_more) {
        history_exhausted_.insert(exhausted_key);
    }
    if (kline_store_ && kline_store_->ready() && !upstream->bars.empty()) {
        kline_store_->put_bars(symbol, duration_ns, upstream->bars);
        kline_store_->flush();
    }
    upstream->source = upstream->source.empty() ? "tq" : upstream->source;
    co_return upstream;
}

asio::awaitable<void> MarketDataSession::subscribe_quotes(std::vector<std::string> symbols) {
    for (const auto& sym : symbols) {
        auto& q = data_.quotes.get_or_create(sym);
        if (q.instrument_id.empty()) {
            q.instrument_id = sym;
        }
    }
    if (md_ && !symbols.empty()) {
        co_await md_->subscribe(symbols);
    }
}

asio::awaitable<void>
MarketDataSession::subscribe_kline(std::string symbol, int64_t duration_ns, int view_width) {
    if (view_width <= 0) {
        view_width = 200;
    }
    auto& k = data_.klines.get_or_create(symbol, duration_ns, view_width);
    if (static_cast<int>(k.capacity) < view_width) {
        k.capacity = static_cast<uint64_t>(view_width);
    }
    hydrate_kline_cache(symbol, duration_ns, view_width, k);
    if (md_) {
        co_await md_->subscribe_kline(
            symbol, duration_ns, remote_kline_width(symbol, duration_ns, view_width));
    }
}

asio::awaitable<void>
MarketDataSession::release(std::vector<std::string>                     symbols,
                           std::vector<std::pair<std::string, int64_t>> klines) {
    if (md_ && (!symbols.empty() || !klines.empty())) {
        co_await md_->release(symbols, klines);
    }
}

} // namespace tqsdk
