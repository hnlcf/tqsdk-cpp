#include "tqsdk/gateway/kline_history_service.h"

namespace tqsdk {

using json = nlohmann::json;

asio::awaitable<ipc::ServiceResponse>
KlineHistoryService::handle(const ipc::ServiceRequest& request) {
    ipc::ServiceResponse response;
    response.rid = request.rid;

    if (request.method != "fetch") {
        response.error = fmt::format("unsupported md_history method '{}'", request.method);
        co_return response;
    }
    if (md_ == nullptr) {
        response.error = "no market-data gateway on this connection";
        co_return response;
    }

    std::string symbol;
    int64_t     duration_ns = 0;
    int64_t     before_ns   = 0;
    int         limit       = 0;
    try {
        symbol      = request.params.at("symbol").get<std::string>();
        duration_ns = request.params.at("duration_ns").get<int64_t>();
        before_ns   = request.params.at("before_ns").get<int64_t>();
        limit       = request.params.at("limit").get<int>();
    } catch (const std::exception& e) {
        response.error = fmt::format("bad md_history params: {}", e.what());
        co_return response;
    }
    if (symbol.empty() || duration_ns <= 0 || before_ns <= 0 || limit <= 0) {
        response.error = "symbol/duration_ns/before_ns/limit must be positive";
        co_return response;
    }

    auto page = co_await md_->fetch_kline_history(symbol, duration_ns, before_ns, limit);
    if (!page) {
        response.error = page.error();
        co_return response;
    }

    json bars = json::array();
    for (const auto& bar : page->bars) {
        bars.push_back(bar);
    }
    response.ok     = true;
    response.result = json{
        {"bars", std::move(bars)},
        {"has_more", page->has_more},
        {"source", page->source.empty() ? "tq" : page->source},
    };
    co_return response;
}

} // namespace tqsdk
