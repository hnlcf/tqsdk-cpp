#include "tqsdk/node/data/history_router.h"

namespace tqsdk {

namespace {

int64_t history_now_ns() {
    return std::chrono::duration_cast<std::chrono::nanoseconds>(
               std::chrono::system_clock::now().time_since_epoch())
        .count();
}

} // namespace

HistoryRouter::HistoryRouter(std::unique_ptr<HistoryProvider> archive,
                             HistoryProvider*                 fallback,
                             bool                             archive_first,
                             bool                             fallback_enabled,
                             int                              failure_threshold,
                             int                              cooldown_seconds,
                             int                              cache_ttl_seconds)
    : archive_(std::move(archive)),
      fallback_(fallback),
      archive_first_(archive_first),
      fallback_enabled_(fallback_enabled),
      failure_threshold_(std::max(1, failure_threshold)),
      cooldown_seconds_(std::max(1, cooldown_seconds)),
      cache_ttl_seconds_(std::max(0, cache_ttl_seconds)) {}

bool HistoryRouter::circuit_open() const {
    const auto open_until = circuit_open_until_ns_.load();
    if (open_until == 0) {
        return false;
    }
    if (history_now_ns() >= open_until) {
        circuit_open_until_ns_ = 0;
        consecutive_failures_  = 0;
        return false;
    }
    return true;
}

void HistoryRouter::record_archive_failure() {
    ++archive_failures_;
    const int failures = ++consecutive_failures_;
    if (failures >= failure_threshold_) {
        circuit_open_until_ns_ = history_now_ns() + int64_t(cooldown_seconds_) * 1000000000LL;
        consecutive_failures_  = 0;
        ++circuit_opens_;
    }
}

void HistoryRouter::record_archive_success() {
    consecutive_failures_  = 0;
    circuit_open_until_ns_ = 0;
}

std::optional<KlineHistoryResult> HistoryRouter::cache_get(const CacheKey& key) {
    if (cache_ttl_seconds_ == 0) {
        return std::nullopt;
    }
    std::lock_guard lock(cache_mutex_);
    const auto      it = cache_.find(key);
    if (it == cache_.end()) {
        return std::nullopt;
    }
    if (history_now_ns() >= it->second.expires_ns) {
        cache_.erase(it);
        return std::nullopt;
    }
    ++cache_hits_;
    return it->second.page;
}

void HistoryRouter::cache_put(const CacheKey& key, const KlineHistoryResult& page) {
    if (cache_ttl_seconds_ == 0) {
        return;
    }
    std::lock_guard lock(cache_mutex_);
    cache_[key] = CacheEntry{page, history_now_ns() + int64_t(cache_ttl_seconds_) * 1000000000LL};
    while (cache_.size() > 512) {
        cache_.erase(cache_.begin());
    }
}

HistoryRouter::~HistoryRouter() = default;

asio::awaitable<KlineHistoryResult> HistoryRouter::fetch_kline_history(const std::string& symbol,
                                                                       int64_t duration_ns,
                                                                       int64_t before_ns,
                                                                       int     limit) {
    const std::string                 owned_symbol = symbol;
    const CacheKey                    cache_key{owned_symbol, duration_ns, before_ns, limit};
    std::optional<KlineHistoryResult> archived;

    if (archive_first_ && archive_) {
        if (auto cached = cache_get(cache_key); cached.has_value()) {
            ++archive_hits_;
            co_return std::move(*cached);
        }
        if (circuit_open()) {
            ++circuit_skips_;
            ++archive_misses_;
        } else {
            archived =
                co_await archive_->fetch_kline_history(owned_symbol, duration_ns, before_ns, limit);
            if (archived && archived->has_value()) {
                record_archive_success();
            } else if (archived) {
                record_archive_failure();
            }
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
                cache_put(cache_key, page);
                co_return page;
            }
            ++archive_misses_;
        }
    }

    if (fallback_enabled_ && fallback_ != nullptr) {
        ++fallbacks_;
        auto fallback =
            co_await fallback_->fetch_kline_history(owned_symbol, duration_ns, before_ns, limit);
        if (fallback && fallback->source.empty()) {
            fallback->source = "tq";
        }
        if (fallback && fallback.has_value()) {
            cache_put(cache_key, *fallback);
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
        if (circuit_open()) {
            ++circuit_skips_;
            co_return std::unexpected(std::string("archive history circuit open"));
        }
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
                          {"archive_failures", archive_failures_.load()},
                          {"circuit_opens", circuit_opens_.load()},
                          {"circuit_skips", circuit_skips_.load()},
                          {"cache_hits", cache_hits_.load()},
                          {"circuit_open", circuit_open()},
                          {"archive", archive_ ? archive_->metrics() : nlohmann::json::object()}};
}

} // namespace tqsdk
