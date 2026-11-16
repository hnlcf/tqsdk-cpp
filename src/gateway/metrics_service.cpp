#include "tqsdk/gateway/metrics_service.h"

#include "tqsdk/base/gateway/market_data_gateway.h"
#include "tqsdk/base/gateway/trading_gateway.h"
#include "tqsdk/base/util/metrics.h"

#include <unistd.h>

namespace tqsdk {

MetricsService::MetricsService(MarketDataGateway* md, TradingGateway* td)
    : md_(md),
      td_(td) {}

asio::awaitable<ipc::ServiceResponse> MetricsService::handle(const ipc::ServiceRequest& request) {
    ipc::ServiceResponse response;
    response.rid = request.rid;
    if (request.method != "snapshot") {
        response.error = fmt::format("unknown metrics method '{}'", request.method);
        co_return response;
    }

    // 抓取频率远低于行情/交易事件；这里才读取一次快照。
    auto process         = metrics::snapshot();
    process["pid"]       = static_cast<std::int64_t>(::getpid());
    process["uptime_ms"] = std::chrono::duration_cast<std::chrono::milliseconds>(
                               std::chrono::steady_clock::now() - started_at_)
                               .count();

    nlohmann::json result = nlohmann::json::object();
    result["process"]     = std::move(process);
    if (md_ != nullptr) {
        result["md"] = md_->metrics();
    }
    if (td_ != nullptr) {
        result["td"] = td_->metrics();
    }
    response.ok     = true;
    response.result = std::move(result);
    co_return response;
}

} // namespace tqsdk
