#include "tqsdk/node/data/history_router.h"

namespace tqsdk {

HistoryRouter::HistoryRouter(std::unique_ptr<HistoryProvider> archive,
                             HistoryProvider*                 fallback,
                             bool                             archive_first,
                             bool                             fallback_enabled)
    : archive_(std::move(archive)),
      fallback_(fallback),
      archive_first_(archive_first),
      fallback_enabled_(fallback_enabled) {}

HistoryRouter::~HistoryRouter() = default;

asio::awaitable<KlineHistoryResult> HistoryRouter::fetch_kline_history(const std::string& symbol,
                                                                       int64_t duration_ns,
                                                                       int64_t before_ns,
                                                                       int     limit) {
    const std::string                 owned_symbol = symbol;
    std::optional<KlineHistoryResult> archived;

    if (archive_first_ && archive_) {
        archived =
            co_await archive_->fetch_kline_history(owned_symbol, duration_ns, before_ns, limit);
        bool usable = false;
        if (archived && archived->has_value()) {
            if (!(*archived)->bars.empty()) {
                usable = true;
            } else {
                auto coverage = co_await archive_->history_coverage(owned_symbol, duration_ns);
                if (coverage) {
                    usable = coverage->found && coverage->history_complete &&
                             before_ns <= coverage->latest_ns + duration_ns;
                }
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

    if (fallback_enabled_ && fallback_ != nullptr) {
        ++fallbacks_;
        auto fallback =
            co_await fallback_->fetch_kline_history(owned_symbol, duration_ns, before_ns, limit);
        if (fallback && fallback->source.empty()) {
            fallback->source = "tq";
        }
        if (fallback || !archived) {
            co_return fallback;
        }
    }

    if (archived && archived->has_value()) {
        co_return std::move((*archived).value());
    }
    if (archived) {
        co_return std::move(*archived);
    }
    co_return std::unexpected("history unavailable: archive and fallback are disabled");
}

asio::awaitable<std::expected<HistoryCoverage, std::string>>
HistoryRouter::history_coverage(const std::string& symbol, int64_t duration_ns) {
    if (archive_) {
        co_return co_await archive_->history_coverage(symbol, duration_ns);
    }
    co_return std::unexpected(std::string("archive history coverage unavailable"));
}

nlohmann::json HistoryRouter::metrics() const {
    return nlohmann::json{{"kind", "history_router"},
                          {"archive_first", archive_first_},
                          {"fallback_enabled", fallback_enabled_},
                          {"archive_hits", archive_hits_.load()},
                          {"archive_misses", archive_misses_.load()},
                          {"fallbacks", fallbacks_.load()},
                          {"archive", archive_ ? archive_->metrics() : nlohmann::json::object()}};
}

} // namespace tqsdk
