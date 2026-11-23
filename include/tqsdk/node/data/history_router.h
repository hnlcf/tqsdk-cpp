#pragma once

#include "tqsdk/base/gateway/history_provider.h"

#include <map>
#include <mutex>

namespace tqsdk {

namespace asio = boost::asio;

/// node 侧历史路由：archive-first，未覆盖时明确回退到实时网关的历史接口。
/// 它只做历史查询，不参与实时行情订阅。
class HistoryRouter final : public HistoryProvider {
public:
    HistoryRouter(std::unique_ptr<HistoryProvider> archive,
                  HistoryProvider*                 fallback,
                  bool                             archive_first     = true,
                  bool                             fallback_enabled  = true,
                  int                              failure_threshold = 3,
                  int                              cooldown_seconds  = 30,
                  int                              cache_ttl_seconds = 5);

    ~HistoryRouter() override;

    asio::awaitable<KlineHistoryResult> fetch_kline_history(const std::string& symbol,
                                                            int64_t            duration_ns,
                                                            int64_t            before_ns,
                                                            int                limit) override;

    asio::awaitable<std::expected<HistoryCoverage, std::string>>
    history_coverage(const std::string& symbol, int64_t duration_ns) override;

    nlohmann::json metrics() const override;

    HistoryProvider* archive_provider() const noexcept { return archive_.get(); }

private:
    struct CacheEntry {
        KlineHistoryResult page;
        int64_t            expires_ns = 0;
    };
    struct CacheKey {
        std::string symbol;
        int64_t     duration_ns                        = 0;
        int64_t     before_ns                          = 0;
        int         limit                              = 0;
        auto        operator<=>(const CacheKey&) const = default;
    };

    bool                              circuit_open() const;
    void                              record_archive_failure();
    void                              record_archive_success();
    std::optional<KlineHistoryResult> cache_get(const CacheKey& key);
    void cache_put(const CacheKey& key, const KlineHistoryResult& page);

    std::unique_ptr<HistoryProvider> archive_;
    HistoryProvider*                 fallback_          = nullptr;
    bool                             archive_first_     = true;
    bool                             fallback_enabled_  = true;
    int                              failure_threshold_ = 3;
    int                              cooldown_seconds_  = 30;
    int                              cache_ttl_seconds_ = 5;
    std::atomic<uint64_t>            archive_hits_{0};
    std::atomic<uint64_t>            archive_misses_{0};
    std::atomic<uint64_t>            fallbacks_{0};
    std::atomic<uint64_t>            archive_failures_{0};
    std::atomic<uint64_t>            circuit_opens_{0};
    std::atomic<uint64_t>            circuit_skips_{0};
    std::atomic<uint64_t>            cache_hits_{0};
    mutable std::atomic<int64_t>     circuit_open_until_ns_{0};
    mutable std::atomic<int>         consecutive_failures_{0};
    mutable std::mutex               cache_mutex_;
    std::map<CacheKey, CacheEntry>   cache_;
};

} // namespace tqsdk
