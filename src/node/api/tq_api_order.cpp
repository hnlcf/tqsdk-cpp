#include "tqsdk/node/api/tqapi.h"

#include "tqsdk/node/api/tq_trading_service.h"

namespace tqsdk {

asio::awaitable<Order*> TqApi::insert_order(const InsertOrderReq&  req,
                                            std::optional<OrderId> order_id) {
    co_return co_await trading_->insert_order(req, std::move(order_id));
}

asio::awaitable<TradingServiceResult> TqApi::request_trading_service(
    std::string service,
    std::string method,
    nlohmann::json params,
    std::chrono::milliseconds timeout) {
    if (!td_) {
        co_return TradingServiceResult{false, nlohmann::json::object(), "no trading gateway"};
    }
    co_return co_await td_->request_service(
        std::move(service), std::move(method), std::move(params), timeout);
}

asio::awaitable<CommandAck> TqApi::cancel_order(const CancelOrderReq& req) {
    co_return co_await trading_->cancel_order(req);
}

} // namespace tqsdk
