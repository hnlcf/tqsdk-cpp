#pragma once

#include "tqsdk/base/pch.h"

#include "tqsdk/ipc/gateway_service.h"

namespace tqsdk {

class MarketDataGateway;
class TradingGateway;

/// 只读指标快照服务。
///
/// 设计要点：计数器留在 gw 进程内的轻量 registry，**不把每个计数事件
/// 通过 IPC 发送**。node 只在 `/metrics` 抓取/后台刷新时调用 `snapshot`，
/// 因此服务本身处于低频控制面，不会进入行情/交易热路径。
class MetricsService final : public ipc::IGatewayService {
public:
    MetricsService(MarketDataGateway* md, TradingGateway* td);

    std::string_view name() const noexcept override { return "metrics"; }

    asio::awaitable<ipc::ServiceResponse> handle(const ipc::ServiceRequest& request) override;
    void                                  shutdown() noexcept override {}

private:
    MarketDataGateway*                    md_         = nullptr;
    TradingGateway*                       td_         = nullptr;
    std::chrono::steady_clock::time_point started_at_ = std::chrono::steady_clock::now();
};

} // namespace tqsdk
