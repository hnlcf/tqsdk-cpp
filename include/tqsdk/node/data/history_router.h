#pragma once

#include "tqsdk/base/gateway/history_provider.h"

namespace tqsdk {

namespace asio = boost::asio;

/// node 侧历史路由：archive-first，未覆盖时明确回退到实时网关的历史接口。
/// 它只做历史查询，不参与实时行情订阅。
class HistoryRouter final : public HistoryProvider {
public:
    HistoryRouter(std::unique_ptr<HistoryProvider> archive,
                  HistoryProvider*                 fallback,
                  bool                             archive_first    = true,
                  bool                             fallback_enabled = true);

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
    std::unique_ptr<HistoryProvider> archive_;
    HistoryProvider*                 fallback_         = nullptr;
    bool                             archive_first_    = true;
    bool                             fallback_enabled_ = true;
    std::atomic<uint64_t>            archive_hits_{0};
    std::atomic<uint64_t>            archive_misses_{0};
    std::atomic<uint64_t>            fallbacks_{0};
};

} // namespace tqsdk
