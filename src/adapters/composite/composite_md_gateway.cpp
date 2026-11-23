#include "tqsdk/adapters/composite/composite_md_gateway.h"

namespace tqsdk::adapters {

namespace {

int64_t now_ns() {
    return std::chrono::duration_cast<std::chrono::nanoseconds>(
               std::chrono::system_clock::now().time_since_epoch())
        .count();
}

} // namespace

CompositeMdGateway::CompositeMdGateway(asio::any_io_executor ex,
                                       std::string           tq_host,
                                       std::string           tq_port,
                                       std::string           tq_path,
                                       std::string           archive_endpoint,
                                       std::string           archive_token,
                                       bool                  archive_first,
                                       bool                  tq_fallback,
                                       std::string           tq_ca_file)
    : archive_(std::make_unique<archive::ArchiveMdGateway>(
          ex, std::move(archive_endpoint), std::move(archive_token))),
      live_(std::make_unique<TqMdGateway>(
          ex, std::move(tq_host), std::move(tq_port), std::move(tq_path), std::move(tq_ca_file))),
      archive_first_(archive_first),
      tq_fallback_(tq_fallback) {}

CompositeMdGateway::~CompositeMdGateway() = default;

asio::awaitable<void> CompositeMdGateway::start() {
    co_await archive_->start();
    co_await live_->start();
}

asio::awaitable<void> CompositeMdGateway::stop() {
    co_await live_->stop();
    co_await archive_->stop();
}

asio::awaitable<void> CompositeMdGateway::subscribe(const std::vector<std::string>& symbols) {
    co_await live_->subscribe(symbols);
}

asio::awaitable<void> CompositeMdGateway::subscribe_kline(const std::string& symbol,
                                                          int64_t            duration_ns,
                                                          int                view_width) {
    const std::string owned_symbol = symbol;
    if (archive_first_) {
        const int width = std::clamp(view_width, 1, 2000);
        auto      page  = co_await archive_->fetch_kline_history(
            owned_symbol, duration_ns, now_ns() + duration_ns, width);
        if (page && !page->bars.empty()) {
            nlohmann::json klines                             = nlohmann::json::object();
            klines[owned_symbol]                              = nlohmann::json::object();
            klines[owned_symbol][std::to_string(duration_ns)] = nlohmann::json::array();
            for (const auto& bar : page->bars) {
                klines[owned_symbol][std::to_string(duration_ns)].push_back(bar);
            }
            co_await live_->output().async_send(
                MarketDataEvent{MarketDataEvent::Kind::Diff, std::move(klines), {}});
        }
    }
    // live 订阅始终建立：archive 只负责历史种子，后续增量必须来自 TQ。
    co_await live_->subscribe_kline(owned_symbol, duration_ns, view_width);
}

asio::awaitable<KlineHistoryResult> CompositeMdGateway::fetch_kline_history(
    const std::string& symbol, int64_t duration_ns, int64_t before_ns, int limit) {
    const std::string                 owned_symbol = symbol;
    std::optional<KlineHistoryResult> archived;
    if (archive_first_) {
        archived =
            co_await archive_->fetch_kline_history(owned_symbol, duration_ns, before_ns, limit);
        bool usable = false;
        if (archived && archived->has_value() && !(*archived)->bars.empty()) {
            usable = true;
        } else if (archived && archived->has_value()) {
            auto coverage = co_await archive_->coverage(owned_symbol, duration_ns);
            if (coverage) {
                // 只有 archive 明确已经覆盖到底，空页才是合法空页；如果请求
                // 的是 archive 最新窗口之后的位置，也必须回退 TQ。
                usable = coverage->found && coverage->history_complete &&
                         before_ns <= coverage->latest_ns + duration_ns;
            }
        }
        if (usable) {
            ++archive_hits_;
            auto page = std::move((*archived).value());
            if (page.source.empty()) {
                page.source = "archive";
            }
            co_return page;
        }
        ++archive_misses_;
    }

    if (tq_fallback_) {
        ++tq_fallbacks_;
        auto live =
            co_await live_->fetch_kline_history(owned_symbol, duration_ns, before_ns, limit);
        if (live && live->source.empty()) {
            live->source = "tq";
        }
        if (live || !archived) {
            co_return live;
        }
    }

    if (archived && archived->has_value()) {
        co_return std::move((*archived).value());
    }
    if (archived) {
        co_return std::move(*archived);
    }
    co_return std::unexpected("archive-first history unavailable and TQ fallback disabled");
}

asio::awaitable<void>
CompositeMdGateway::release(const std::vector<std::string>&                     symbols,
                            const std::vector<std::pair<std::string, int64_t>>& klines) {
    co_await live_->release(symbols, klines);
}

nlohmann::json CompositeMdGateway::metrics() const {
    return nlohmann::json{
        {"kind", "composite"},
        {"archive_first", archive_first_},
        {"tq_fallback", tq_fallback_},
        {"archive_hits", archive_hits_.load()},
        {"archive_misses", archive_misses_.load()},
        {"tq_fallbacks", tq_fallbacks_.load()},
        {"archive", archive_->metrics()},
        {"live", live_->metrics()},
    };
}

} // namespace tqsdk::adapters
