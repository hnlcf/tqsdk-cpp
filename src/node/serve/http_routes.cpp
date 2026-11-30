#include "tqsdk/node/data/tick_store.h"
#include "tqsdk/node/option/option_analytics.h"
#include "tqsdk/node/serve/http_server.h"

#include "tqsdk/base/trading/holiday_calendar.h"
#include "tqsdk/node/config/node_engine_factory.h"
#include "tqsdk/node/trading/trading_status.h"
#include "http_route_handlers.h"

#include "tqsdk/base/domain/sentinel.h"
#include "tqsdk/base/util/json_value.h"
#include "tqsdk/node/serve/json_convert.h"
#include "tqsdk/node/serve/snapshot_service.h"

namespace tqsdk {
namespace serve {

/// 每个路由 handler 一个方法；setup_routes() 只保留路由表。
/// RouteHandlers 通过 owner 访问 HttpServer 状态；handler 参数仍是显式传参。

asio::awaitable<ServeResult<json>> HttpServer::RouteHandlers::healthz() {
    co_return json{{"ok", true},
                   {"package", tqsdk::kPackageName},
                   {"version", tqsdk::kVersion},
                   {"package_aliases", tqsdk::kPackageAliases}};
}

asio::awaitable<Response> HttpServer::RouteHandlers::readyz() {
    auto     body = api_->readiness_json();
    Response response;
    response.status =
        body.value("ready", false) ? http::status::ok : http::status::service_unavailable;
    response.body = std::move(body);
    co_return response;
}

asio::awaitable<ServeResult<json>> HttpServer::RouteHandlers::metrics() {
    auto out  = api_->metrics_json();
    out["ws"] = owner.ws_metrics_json();
    co_return out;
}

asio::awaitable<ServeResult<json>> HttpServer::RouteHandlers::accounts() {
    if (accounts_ == nullptr) {
        co_return json{
            {"default", "default"},
            {"accounts", json::array({json{{"account_id", "default"}, {"ready", api_->ready()}}})}};
    }
    json out = json::array();
    for (const auto& id : accounts_->account_ids()) {
        auto account = accounts_->find_account(id);
        if (!account) {
            continue;
        }
        auto context = accounts_->find_context(id);
        out.push_back(json{{"account_id", id},
                           {"label", context ? context->label() : std::string{}},
                           {"primary", accounts_->is_primary_account(id)},
                           {"ready", account->ready()},
                           {"account", account_to_json(account->get_account())}});
    }
    co_return json{{"default", accounts_->default_account_id()}, {"accounts", std::move(out)}};
}

bool HttpServer::RouteHandlers::validate_dynamic_ipc(const DynamicIpcRequest& ipc,
                                                     std::string&             error) const {
    if (ipc.transport == "uds") {
        if (ipc.socket.empty() || ipc.socket.front() != '/') {
            error = "uds transport requires an absolute socket path";
            return false;
        }
        return true;
    }
    if (ipc.transport != "tcp") {
        error = "transport must be tcp or uds";
        return false;
    }
    if (ipc.tcp_host != "127.0.0.1" && ipc.tcp_host != "::1" && ipc.tcp_host != "localhost") {
        error = "dynamic account gateway must be loopback";
        return false;
    }
    if (ipc.tcp_port == 0) {
        error = "tcp_port is required";
        return false;
    }
    return true;
}

asio::awaitable<ServeResult<json>>
HttpServer::RouteHandlers::create_account(DynamicAccountRequest request, PeerAddress peer) {
    if (accounts_ == nullptr) {
        co_return make_serve_error(http::status::service_unavailable,
                                   json{{"error", "multi-account manager not enabled"}},
                                   ServeErrorCode::service_unavailable);
    }
    if (!account_api_allowed(peer.value)) {
        co_return make_serve_error(http::status::forbidden,
                                   json{{"error", "account API requires node auth or loopback"}},
                                   ServeErrorCode::service_unavailable);
    }
    if (owner.io_context_ == nullptr) {
        co_return make_serve_error(http::status::service_unavailable,
                                   json{{"error", "dynamic account IO context unavailable"}},
                                   ServeErrorCode::service_unavailable);
    }
    const auto valid_id = [](const std::string& id) {
        return !id.empty() && id.size() <= 64 &&
               std::all_of(id.begin(), id.end(), [](unsigned char c) {
                   return std::isalnum(c) != 0 || c == '-' || c == '_' || c == '.';
               });
    };
    if (!valid_id(request.id)) {
        co_return make_serve_error(http::status::bad_request,
                                   json{{"error", "account id must be 1-64 chars [A-Za-z0-9._-]"}},
                                   ServeErrorCode::invalid_body);
    }
    if (request.label.size() > 80) {
        co_return make_serve_error(http::status::bad_request,
                                   json{{"error", "account label is too long"}},
                                   ServeErrorCode::invalid_body);
    }
    if (request.id == accounts_->primary_account_id()) {
        co_return make_serve_error(http::status::conflict,
                                   json{{"error", "primary account already exists"}},
                                   ServeErrorCode::invalid_body);
    }
    if (accounts_->find_account(request.id) != nullptr) {
        co_return make_serve_error(http::status::conflict,
                                   json{{"error", "account already exists"}},
                                   ServeErrorCode::invalid_body);
    }
    std::string ipc_error;
    if (!validate_dynamic_ipc(request.ipc, ipc_error)) {
        co_return make_serve_error(http::status::bad_request,
                                   json{{"error", std::move(ipc_error)}},
                                   ServeErrorCode::invalid_body);
    }

    IpcConfig ipc;
    ipc.name      = fmt::format("dyn-{}", request.id);
    ipc.transport = request.ipc.transport == "uds" ? IpcTransport::Uds : IpcTransport::Tcp;
    ipc.socket    = request.ipc.socket;
    ipc.tcp_host  = request.ipc.tcp_host;
    ipc.tcp_port  = request.ipc.tcp_port;
    ipc.encoding =
        request.ipc.encoding == "json" ? ipc::FrameEncoding::Json : ipc::FrameEncoding::MessagePack;
    ipc.handshake_timeout  = std::chrono::milliseconds(request.ipc.handshake_timeout_ms);
    ipc.heartbeat_interval = std::chrono::milliseconds(request.ipc.heartbeat_interval_ms);
    ipc.heartbeat_timeout  = std::chrono::milliseconds(request.ipc.heartbeat_timeout_ms);
    auto account_cfg       = make_remote_engine_config(ipc, request.id);
    auto account_result =
        co_await try_make_tqapi(*owner.io_context_, account_cfg, owner.data_ex_, nullptr);
    if (!account_result) {
        co_return make_serve_error(
            http::status::bad_gateway,
            json{{"error", "dynamic account gateway connect failed"},
                 {"detail", account_result.error().detail},
                 {"code", gateway::gateway_error_name(account_result.error().code)}},
            ServeErrorCode::service_unavailable);
    }
    auto api = std::shared_ptr<TqApi>(std::move(*account_result));
    if (!accounts_->add_account(request.id, std::move(api), request.label)) {
        co_return make_serve_error(http::status::conflict,
                                   json{{"error", "account already exists"}},
                                   ServeErrorCode::invalid_body);
    }
    SPDLOG_INFO("[node] dynamic account {} attached to {}:{}",
                request.id,
                request.ipc.tcp_host,
                request.ipc.tcp_port);
    co_return json{
        {"account_id", request.id}, {"label", request.label}, {"primary", false}, {"ready", false}};
}

asio::awaitable<ServeResult<json>> HttpServer::RouteHandlers::delete_account(std::string account_id,
                                                                             PeerAddress peer) {
    if (accounts_ == nullptr) {
        co_return make_serve_error(http::status::service_unavailable,
                                   json{{"error", "multi-account manager not enabled"}},
                                   ServeErrorCode::service_unavailable);
    }
    if (!account_api_allowed(peer.value)) {
        co_return make_serve_error(http::status::forbidden,
                                   json{{"error", "account API requires node auth or loopback"}},
                                   ServeErrorCode::service_unavailable);
    }
    if (accounts_->is_primary_account(account_id)) {
        co_return make_serve_error(http::status::conflict,
                                   json{{"error", "primary account cannot be removed"}},
                                   ServeErrorCode::invalid_body);
    }
    if (!accounts_->remove_account(account_id)) {
        co_return make_serve_error(http::status::not_found,
                                   json{{"error", "account not found"}},
                                   ServeErrorCode::not_found);
    }
    SPDLOG_INFO("[node] dynamic account {} removed", account_id);
    co_return json{{"removed", true}, {"account_id", account_id}};
}

asio::awaitable<ServeResult<json>> HttpServer::RouteHandlers::holiday_status() {
    co_return HolidayCalendar::global().status_json();
}

asio::awaitable<ServeResult<json>>
HttpServer::RouteHandlers::trading_status(Query<AccountQuery> query) {
    auto selected_result = account_api(query.value.account);
    if (!selected_result) {
        co_return std::unexpected(selected_result.error());
    }
    TqApi* selected = *selected_result;
    co_return TradingStatus::from_phase(selected->session_phase()).to_json();
}

asio::awaitable<Response> HttpServer::RouteHandlers::websocket_upgrade() {
    co_return Response{
        http::status::upgrade_required, json{{"error", "websocket upgrade required"}}, {}};
}

void HttpServer::setup_routes() {
    route_handlers_     = std::make_shared<RouteHandlers>(*this);
    const auto handlers = route_handlers_;
    const auto ws_path  = ws_->options().path;
    router_.add({
        {http::verb::get, "/healthz", make_entry([handlers]() { return handlers->healthz(); })},
        {http::verb::get, "/readyz", make_entry([handlers]() { return handlers->readyz(); })},
        {http::verb::get, "/metrics", make_entry([handlers]() { return handlers->metrics(); })},
        {http::verb::get, "/portfolio", make_entry([handlers]() { return handlers->portfolio(); })},
        {http::verb::get,
         "/settlement",
         make_entry([handlers](Query<SettlementQuery> query, PeerAddress peer) {
             return handlers->settlement(std::move(query), std::move(peer));
         })},
        {http::verb::get,
         "/settlement/confirm-status",
         make_entry([handlers](Query<SettlementQuery> query, PeerAddress peer) {
             return handlers->settlement_confirm_status(std::move(query), std::move(peer));
         })},
        {http::verb::post,
         "/settlement/confirm",
         make_entry([handlers](Query<AccountQuery>      query,
                               SettlementConfirmRequest request,
                               PeerAddress              peer) {
             return handlers->settlement_confirm(
                 std::move(query), std::move(request), std::move(peer));
         })},
        {http::verb::get,
         "/transfer/limits",
         make_entry([handlers](Query<AccountQuery> query, PeerAddress peer) {
             return handlers->transfer_limits(std::move(query), std::move(peer));
         })},
        {http::verb::get,
         "/transfer/banks",
         make_entry([handlers](Query<AccountQuery> query, PeerAddress peer) {
             return handlers->transfer_banks(std::move(query), std::move(peer));
         })},
        {http::verb::get,
         "/transfer/registration",
         make_entry([handlers](Query<TransferSerialQuery> query, PeerAddress peer) {
             return handlers->transfer_registration(std::move(query), std::move(peer));
         })},
        {http::verb::post,
         "/transfer/balance",
         make_entry(
             [handlers](Query<AccountQuery> query, BankBalanceRequest request, PeerAddress peer) {
                 return handlers->transfer_balance(
                     std::move(query), std::move(request), std::move(peer));
             })},
        {http::verb::post,
         "/transfer",
         make_entry(
             [handlers](Query<AccountQuery> query, TransferRequest request, PeerAddress peer) {
                 return handlers->transfer_submit(
                     std::move(query), std::move(request), std::move(peer));
             })},
        {http::verb::get,
         "/transfer/serial",
         make_entry([handlers](Query<TransferSerialQuery> query, PeerAddress peer) {
             return handlers->transfer_serial(std::move(query), std::move(peer));
         })},
        {http::verb::get, "/accounts", make_entry([handlers]() { return handlers->accounts(); })},
        {http::verb::post,
         "/accounts",
         make_entry([handlers](DynamicAccountRequest request, PeerAddress peer) {
             return handlers->create_account(std::move(request), std::move(peer));
         })},
        {http::verb::delete_,
         "/accounts/{id}",
         make_entry([handlers](std::string account_id, PeerAddress peer) {
             return handlers->delete_account(std::move(account_id), std::move(peer));
         })},
        {http::verb::get, "/holiday/status", make_entry([handlers]() {
             return handlers->holiday_status();
         })},
        {http::verb::get, "/trading-status", make_entry([handlers](Query<AccountQuery> query) {
             return handlers->trading_status(std::move(query));
         })},
        {http::verb::get, "/catalog/status", make_entry([handlers]() {
             return handlers->catalog_status();
         })},
        {http::verb::get, "/catalog/instruments", make_entry([handlers](Query<CatalogQuery> query) {
             return handlers->catalog_instruments(std::move(query));
         })},
        {http::verb::get,
         "/catalog/instruments/{instrument_id}",
         make_entry([handlers](std::string instrument_id) {
             return handlers->catalog_instrument(std::move(instrument_id));
         })},
        {http::verb::get, "/catalog/options/products", make_entry([handlers]() {
             return handlers->option_products();
         })},
        {http::verb::get,
         "/catalog/option-chain/{underlying}",
         make_entry([handlers](std::string underlying) {
             return handlers->option_chain(std::move(underlying));
         })},
        {http::verb::get,
         "/option/analytics/{underlying}",
         make_entry([handlers](std::string underlying, Query<OptionAnalyticsQuery> query) {
             return handlers->option_analytics(std::move(underlying), std::move(query));
         })},
        {http::verb::get,
         "/option/surface/{underlying}",
         make_entry([handlers](std::string underlying, Query<OptionAnalyticsQuery> query) {
             return handlers->option_surface(std::move(underlying), std::move(query));
         })},
        {http::verb::get, "/kline-cache/status", make_entry([handlers]() {
             return handlers->kline_cache_status();
         })},
        {http::verb::get, "/tick-cache/status", make_entry([handlers]() {
             return handlers->tick_cache_status();
         })},
        {http::verb::get, "/quote/{symbol}", make_entry([handlers](std::string symbol) {
             return handlers->quote(std::move(symbol));
         })},
        {http::verb::get, "/quotes", make_entry([handlers](Query<QuoteBatchQuery> query) {
             return handlers->quotes(std::move(query));
         })},
        {http::verb::get,
         "/ticks/{symbol}",
         make_entry([handlers](std::string symbol, Query<TickQuery> query) {
             return handlers->ticks(std::move(symbol), std::move(query));
         })},
        {http::verb::get, "/trading-snapshot", make_entry([handlers](Query<AccountQuery> query) {
             return handlers->trading_snapshot(std::move(query));
         })},
        {http::verb::get,
         "/kline/{symbol}/{duration_ns}",
         make_entry(
             [handlers](std::string symbol, std::int64_t duration_ns, Query<KlineQuery> query) {
                 return handlers->kline(std::move(symbol), duration_ns, std::move(query));
             })},
        {http::verb::get, "/account", make_entry([handlers](Query<AccountQuery> query) {
             return handlers->account(std::move(query));
         })},
        {http::verb::get, "/orders", make_entry([handlers](Query<AccountQuery> query) {
             return handlers->orders(std::move(query));
         })},
        {http::verb::get, "/trades", make_entry([handlers](Query<AccountQuery> query) {
             return handlers->trades(std::move(query));
         })},
        {http::verb::get, "/positions", make_entry([handlers](Query<AccountQuery> query) {
             return handlers->positions(std::move(query));
         })},
        {http::verb::post,
         "/order",
         make_entry([handlers](Query<AccountQuery> query, InsertOrderReq request) {
             return handlers->insert_order(std::move(query), std::move(request));
         })},
        {http::verb::post,
         "/pre-insert",
         make_entry([handlers](Query<AccountQuery> query, InsertOrderReq request) {
             return handlers->pre_insert_order(std::move(query), std::move(request));
         })},
        {http::verb::post, "/orders/cancel-all", make_entry([handlers](Query<AccountQuery> query) {
             return handlers->cancel_all_orders(std::move(query));
         })},
        {http::verb::post,
         "/positions/flatten",
         make_entry([handlers](Query<AccountQuery> query, FlattenRequest request) {
             return handlers->flatten_positions(std::move(query), std::move(request));
         })},
        {http::verb::post,
         "/positions/roll",
         make_entry([handlers](Query<AccountQuery> query, RollPositionRequest request) {
             return handlers->roll_position(std::move(query), std::move(request));
         })},
        {http::verb::post,
         "/positions/reverse",
         make_entry([handlers](Query<AccountQuery> query, ReversePositionRequest request) {
             return handlers->reverse_position(std::move(query), std::move(request));
         })},
        {http::verb::delete_,
         "/order/{id}",
         make_entry([handlers](std::string order_id, Query<AccountQuery> query) {
             return handlers->cancel_order(std::move(order_id), std::move(query));
         })},
        {http::verb::post,
         "/task/target",
         make_entry([handlers](Query<AccountQuery> query, TargetTaskRequest request) {
             return handlers->target_create(std::move(query), std::move(request));
         })},
        {http::verb::delete_,
         "/task/target/{id}",
         make_entry([handlers](std::string task_id, Query<AccountQuery> query) {
             return handlers->target_delete(std::move(task_id), std::move(query));
         })},
        {http::verb::post,
         "/task/order",
         make_entry([handlers](Query<AccountQuery> query, OrderTaskRequest request) {
             return handlers->order_task_create(std::move(query), std::move(request));
         })},
        {http::verb::delete_,
         "/task/order/{id}",
         make_entry([handlers](std::string task_id, Query<AccountQuery> query) {
             return handlers->order_task_delete(std::move(task_id), std::move(query));
         })},
        {http::verb::get, "/tasks", make_entry([handlers](Query<AccountQuery> query) {
             return handlers->tasks(std::move(query));
         })},
        {http::verb::post,
         "/algo",
         make_entry([handlers](Query<AccountQuery> query, AlgoTaskRequest request) {
             return handlers->algo_create(std::move(query), std::move(request));
         })},
        {http::verb::get, "/algos", make_entry([handlers](Query<AccountQuery> query) {
             return handlers->algos(std::move(query));
         })},
        {http::verb::delete_,
         "/algo/{id}",
         make_entry([handlers](std::string task_id, Query<AccountQuery> query) {
             return handlers->algo_delete(std::move(task_id), std::move(query));
         })},
        {http::verb::get, "/risk/status", make_entry([handlers](Query<AccountQuery> query) {
             return handlers->risk_status(std::move(query));
         })},
        {http::verb::delete_, "/risk/rules", make_entry([handlers](Query<AccountQuery> query) {
             return handlers->risk_clear(std::move(query));
         })},
        {http::verb::post,
         "/risk/rules",
         make_entry([handlers](Query<AccountQuery> query, RiskRuleRequest request) {
             return handlers->risk_add(std::move(query), std::move(request));
         })},
        {http::verb::get, ws_path, make_entry([handlers]() {
             return handlers->websocket_upgrade();
         })},
    });
}

} // namespace serve
} // namespace tqsdk
