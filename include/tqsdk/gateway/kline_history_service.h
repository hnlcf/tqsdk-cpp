#pragma once

#include "tqsdk/base/pch.h"

#include "tqsdk/base/gateway/market_data_gateway.h"
#include "tqsdk/ipc/gateway_service.h"

namespace tqsdk {

/// 把行情网关的历史 K 线拉取能力暴露为 IPC service。
///
/// node -> gateway:
///   service = "md_history", method = "fetch"
///   params  = {symbol, duration_ns, before_ns, limit}
/// response.result:
///   {bars:[KlineBar...], has_more:bool, source:"tq"}
///
/// 该服务只拉取历史页，不参与实时订阅；因此不会改变 live KlineStream。
class KlineHistoryService final : public ipc::IGatewayService {
public:
    explicit KlineHistoryService(MarketDataGateway* md)
        : md_(md) {}

    std::string_view name() const noexcept override { return "md_history"; }

    asio::awaitable<ipc::ServiceResponse> handle(const ipc::ServiceRequest& request) override;

private:
    MarketDataGateway* md_ = nullptr;
};

} // namespace tqsdk
