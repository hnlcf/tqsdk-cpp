#pragma once

#include "tqsdk/adapters/archive/archive_md_gateway.h"
#include "tqsdk/adapters/tq/tq_md_gateway.h"

namespace tqsdk::adapters {

/// archive-first 行情组合网关。
///
/// - 实时 quote/kline 推送：走 TQ live gateway；
/// - 历史 K 线查询：先查本地 archive，archive 未覆盖/不可用时回退 TQ；
/// - archive 的空页只有在 coverage 明确已到底时才视为命中，否则回退。
class CompositeMdGateway : public MarketDataGateway {
public:
    CompositeMdGateway(asio::any_io_executor ex,
                       std::string           tq_host,
                       std::string           tq_port,
                       std::string           tq_path,
                       std::string           archive_endpoint,
                       std::string           archive_token = {},
                       bool                  archive_first = true,
                       bool                  tq_fallback   = true,
                       std::string           tq_ca_file    = {});

    ~CompositeMdGateway() override;

    asio::awaitable<void> start() override;
    asio::awaitable<void> stop() override;
    asio::awaitable<void> subscribe(const std::vector<std::string>& symbols) override;
    asio::awaitable<void>
    subscribe_kline(const std::string& symbol, int64_t duration_ns, int view_width) override;
    asio::awaitable<KlineHistoryResult> fetch_kline_history(const std::string& symbol,
                                                            int64_t            duration_ns,
                                                            int64_t            before_ns,
                                                            int                limit) override;
    asio::awaitable<void>
    release(const std::vector<std::string>&                     symbols,
            const std::vector<std::pair<std::string, int64_t>>& klines) override;

    Channel<MarketDataEvent>& output() override { return live_->output(); }
    nlohmann::json            metrics() const override;

private:
    std::unique_ptr<archive::ArchiveMdGateway> archive_;
    std::unique_ptr<TqMdGateway>               live_;
    bool                                       archive_first_ = true;
    bool                                       tq_fallback_   = true;
    std::atomic<uint64_t>                      archive_hits_{0};
    std::atomic<uint64_t>                      archive_misses_{0};
    std::atomic<uint64_t>                      tq_fallbacks_{0};
};

} // namespace tqsdk::adapters
