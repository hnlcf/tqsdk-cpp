#include "tqsdk/node/api/tqapi.h"

#include "tqsdk/node/api/tq_trading_service.h"

namespace tqsdk {

asio::awaitable<Order*> TqApi::insert_order(const InsertOrderReq&  req,
                                            std::optional<OrderId> order_id) {
    co_return co_await trading_->insert_order(req, std::move(order_id));
}

asio::awaitable<CommandAck> TqApi::cancel_order(const CancelOrderReq& req) {
    co_return co_await trading_->cancel_order(req);
}

} // namespace tqsdk
