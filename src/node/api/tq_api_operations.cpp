#include "tqsdk/node/api/tqapi.h"

#include "tqsdk/node/api/tq_trading_service.h"

namespace tqsdk {

PreInsertCheck TqApi::pre_insert_order(const InsertOrderReq& req) const {
    return trading_->pre_insert_order(req);
}

asio::awaitable<BatchTradingResult> TqApi::cancel_all_orders() {
    co_return co_await trading_->cancel_all_orders();
}

asio::awaitable<BatchTradingResult> TqApi::flatten_positions(std::string symbol) {
    co_return co_await trading_->flatten_positions(std::move(symbol));
}

asio::awaitable<BatchTradingResult> TqApi::roll_position(const RollPositionRequest& req) {
    co_return co_await trading_->roll_position(req);
}

asio::awaitable<BatchTradingResult> TqApi::reverse_position(const ReversePositionRequest& req) {
    co_return co_await trading_->reverse_position(req);
}

} // namespace tqsdk
