#pragma once

#include "tqsdk/base/domain/kline.h"
#include "tqsdk/base/pch.h"

namespace tqsdk {

namespace asio = boost::asio;

/// 历史 K 线的覆盖信息。只有历史提供者能可靠返回时才有意义。
struct HistoryCoverage {
    bool        found            = false;
    bool        history_complete = false;
    int64_t     earliest_ns      = 0;
    int64_t     latest_ns        = 0;
    std::string status;
};

/// 历史 K 线提供者。与实时 MarketDataGateway 分开，避免把“历史数据源”
/// 伪装成一个完整的行情网关。
class HistoryProvider {
public:
    virtual ~HistoryProvider() = default;

    virtual asio::awaitable<KlineHistoryResult> fetch_kline_history(const std::string& symbol,
                                                                    int64_t            duration_ns,
                                                                    int64_t            before_ns,
                                                                    int                limit) = 0;

    virtual asio::awaitable<std::expected<HistoryCoverage, std::string>>
    history_coverage(const std::string& symbol, int64_t duration_ns) {
        (void)symbol;
        (void)duration_ns;
        co_return std::unexpected(std::string("history coverage is not supported"));
    }

    virtual nlohmann::json metrics() const { return nlohmann::json::object(); }
};

} // namespace tqsdk
