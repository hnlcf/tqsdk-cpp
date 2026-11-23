#pragma once

#include "tqsdk/base/gateway/market_data_gateway.h"
#include "tqsdk/base/pch.h"

namespace tqsdk::archive {

namespace asio = boost::asio;

/// 只读 archive 网关：把 tqsdk-archived 的 HTTP 查询服务适配成 MarketDataGateway。
///
/// 该网关不直接打开 DuckDB；DuckDB 由 tqsdk-archived 独占。它适用于回测、
/// 离线研究和 history fallback，不提供实时 quote 推送。
class ArchiveMdGateway : public MarketDataGateway {
public:
    ArchiveMdGateway(asio::any_io_executor ex, std::string endpoint, std::string token = {});
    ~ArchiveMdGateway() override;

    asio::awaitable<void> start() override;
    asio::awaitable<void> stop() override;
    asio::awaitable<void> subscribe(const std::vector<std::string>& symbols) override;
    asio::awaitable<void>
    subscribe_kline(const std::string& symbol, int64_t duration_ns, int view_width) override;
    asio::awaitable<KlineHistoryResult> fetch_kline_history(const std::string& symbol,
                                                            int64_t            duration_ns,
                                                            int64_t            before_ns,
                                                            int                limit) override;

    using Coverage = HistoryCoverage;

    /// 查询单序列覆盖范围；用于 history router 判断是否需要回退 TQ。
    asio::awaitable<std::expected<Coverage, std::string>> coverage(const std::string& symbol,
                                                                   int64_t            duration_ns);
    asio::awaitable<std::expected<HistoryCoverage, std::string>>
    history_coverage(const std::string& symbol, int64_t duration_ns) override;

    Channel<MarketDataEvent>& output() override { return channel_; }
    nlohmann::json            metrics() const override;

private:
    struct Endpoint {
        std::string host;
        std::string port;
        std::string path;
    };

    static Endpoint parse_endpoint(const std::string& endpoint);
    asio::awaitable<std::expected<nlohmann::json, std::string>> get_json(const std::string& target);
    std::string base_target(const std::string& path) const;
    void        push_error(std::string message);

    asio::any_io_executor    ex_;
    Endpoint                 endpoint_;
    std::string              token_;
    Channel<MarketDataEvent> channel_;
    bool                     started_ = false;
};

} // namespace tqsdk::archive
