#pragma once

#include "tqsdk/base/pch.h"

#include "tqsdk/node/data/data_manager.h"
#include "tqsdk/node/trading/risk_manager.h"
#include "tqsdk/node/trading/trading_operations.h"

namespace tqsdk {

class TradingGateway;

/// TqApi 的交易域组件。
///
/// 负责订单生命周期、预检和账户级批量操作；TqApi 只保留门面转发。
/// 它不拥有网关，也不管理 io_context，因此可以在测试中单独构造。
class TqTradingService {
public:
    TqTradingService(TradingGateway* td, DataManager& data, RiskManager& risk);

    TqTradingService(const TqTradingService&)            = delete;
    TqTradingService& operator=(const TqTradingService&) = delete;

    asio::awaitable<Order*>     insert_order(const InsertOrderReq&  req,
                                             std::optional<OrderId> order_id = std::nullopt);
    asio::awaitable<CommandAck> cancel_order(const CancelOrderReq& req);
    PreInsertCheck              pre_insert_order(const InsertOrderReq& req) const;
    asio::awaitable<BatchTradingResult> cancel_all_orders();
    asio::awaitable<BatchTradingResult> flatten_positions(std::string symbol = {});
    asio::awaitable<BatchTradingResult> roll_position(const RollPositionRequest& req);
    asio::awaitable<BatchTradingResult> reverse_position(const ReversePositionRequest& req);

    std::string next_order_id();

    DataManager&       data() noexcept { return data_; }
    const DataManager& data() const noexcept { return data_; }

private:
    TradingGateway*       td_ = nullptr;
    DataManager&          data_;
    RiskManager&          risk_;
    std::atomic<uint64_t> order_seq_{0};
};

} // namespace tqsdk
