#include "tqsdk/base/pch.h"

#include "http_route_handlers.h"

#include "tqsdk/node/serve/json_convert.h"

namespace tqsdk {
namespace serve {

asio::awaitable<ServeResult<json>>
HttpServer::RouteHandlers::target_create(Query<AccountQuery> query, TargetTaskRequest request) {
    if (request.symbol.empty()) {
        co_return make_serve_error(http::status::bad_request,
                                   json{{"error", "symbol is required"}});
    }
    auto scope_result = account_scope(query.value.account);
    if (!scope_result) {
        co_return std::unexpected(scope_result.error());
    }
    AccountScope scope    = std::move(*scope_result);
    TqApi*       selected = scope.api;
    auto&        tasks    = *scope.tasks;
    selected->get_quote(request.symbol);
    TargetPosPriceMode mode = TargetPosPriceMode::ACTIVE;
    if (request.mode == "PASSIVE") {
        mode = TargetPosPriceMode::PASSIVE;
    } else if (request.mode == "CUSTOM") {
        co_return make_serve_error(http::status::bad_request,
                                   json{{"error", "CUSTOM mode requires a C++ price_provider"}});
    } else if (request.mode != "ACTIVE") {
        co_return make_serve_error(http::status::bad_request, json{{"error", "unknown task mode"}});
    }
    TargetPosOptions options;
    options.max_volume = request.max_volume;
    const auto id      = fmt::format("target-{}", ++tasks.seq);
    auto       task =
        std::make_shared<TargetPosTask>(*selected, request.symbol, mode, std::move(options));
    task->set_target_volume(request.target_volume);
    tasks.targets[id] = std::move(task);
    co_return json{{"success", true},
                   {"task_id", id},
                   {"account", scope.id},
                   {"symbol", request.symbol},
                   {"target_volume", request.target_volume}};
}

asio::awaitable<ServeResult<json>>
HttpServer::RouteHandlers::target_delete(std::string task_id, Query<AccountQuery> query) {
    auto scope_result = account_scope(query.value.account);
    if (!scope_result) {
        co_return std::unexpected(scope_result.error());
    }
    AccountScope scope = std::move(*scope_result);
    auto&        tasks = *scope.tasks;
    auto         it    = tasks.targets.find(task_id);
    if (it == tasks.targets.end()) {
        co_return make_serve_error(http::status::not_found,
                                   json{{"error", "target task not found"}});
    }
    it->second->cancel();
    tasks.targets.erase(it);
    co_return json{{"success", true}, {"task_id", task_id}, {"account", scope.id}};
}

asio::awaitable<ServeResult<json>>
HttpServer::RouteHandlers::order_task_create(Query<AccountQuery> query, OrderTaskRequest request) {
    if (request.order.instrument_id.empty() || request.order.volume == 0) {
        co_return make_serve_error(http::status::bad_request,
                                   json{{"error", "invalid order task"}});
    }
    auto scope_result = account_scope(query.value.account);
    if (!scope_result) {
        co_return std::unexpected(scope_result.error());
    }
    AccountScope scope    = std::move(*scope_result);
    TqApi*       selected = scope.api;
    auto&        tasks    = *scope.tasks;
    const auto   id       = fmt::format("order-{}", ++tasks.seq);
    auto         task     = std::make_shared<InsertOrderTask>(*selected, std::move(request.order));
    tasks.orders[id]      = std::move(task);
    co_return json{{"success", true}, {"task_id", id}, {"account", scope.id}};
}

asio::awaitable<ServeResult<json>>
HttpServer::RouteHandlers::order_task_delete(std::string task_id, Query<AccountQuery> query) {
    auto scope_result = account_scope(query.value.account);
    if (!scope_result) {
        co_return std::unexpected(scope_result.error());
    }
    AccountScope scope = std::move(*scope_result);
    auto&        tasks = *scope.tasks;
    auto         it    = tasks.orders.find(task_id);
    if (it == tasks.orders.end()) {
        co_return make_serve_error(http::status::not_found,
                                   json{{"error", "order task not found"}});
    }
    it->second->cancel();
    tasks.orders.erase(it);
    co_return json{{"success", true}, {"task_id", task_id}, {"account", scope.id}};
}

asio::awaitable<ServeResult<json>> HttpServer::RouteHandlers::tasks(Query<AccountQuery> query) {
    auto scope_result = account_scope(query.value.account);
    if (!scope_result) {
        co_return std::unexpected(scope_result.error());
    }
    AccountScope scope = std::move(*scope_result);
    auto&        tasks = *scope.tasks;

    json targets = json::array();
    for (const auto& [id, task] : tasks.targets) {
        targets.push_back(json{{"task_id", id},
                               {"account", scope.id},
                               {"active", task->active()},
                               {"target_volume", task->target_volume()}});
    }
    json orders = json::array();
    for (const auto& [id, task] : tasks.orders) {
        orders.push_back(json{{"task_id", id},
                              {"account", scope.id},
                              {"active", task->active()},
                              {"filled_volume", task->filled_volume()}});
    }
    json algos = json::array();
    for (const auto& [id, task] : tasks.algos) {
        json snapshot       = task->snapshot();
        snapshot["task_id"] = id;
        snapshot["account"] = scope.id;
        algos.push_back(std::move(snapshot));
    }
    co_return json{{"account", scope.id},
                   {"targets", std::move(targets)},
                   {"orders", std::move(orders)},
                   {"algos", std::move(algos)}};
}

asio::awaitable<ServeResult<json>> HttpServer::RouteHandlers::algo_create(Query<AccountQuery> query,
                                                                          AlgoTaskRequest request) {
    if (request.order.instrument_id.empty() || request.order.volume == 0) {
        co_return make_serve_error(
            http::status::bad_request,
            json{{"error", "order.instrument_id and order.volume are required"}});
    }
    const auto kind = parse_algo_kind(request.algo);
    if (!kind) {
        co_return make_serve_error(http::status::bad_request, json{{"error", "unknown algorithm"}});
    }
    const auto price_mode = parse_algo_price_mode(request.price_mode);
    if (!price_mode) {
        co_return make_serve_error(http::status::bad_request,
                                   json{{"error", "unknown algorithm price mode"}});
    }
    if (request.display_volume == 0) {
        co_return make_serve_error(http::status::bad_request,
                                   json{{"error", "display_volume must be positive"}});
    }
    if (request.levels == 0 || request.levels > 8) {
        co_return make_serve_error(http::status::bad_request,
                                   json{{"error", "levels must be in 1..8"}});
    }
    if (*kind == AlgoKind::TWAP && (request.duration_sec == 0 || request.interval_sec == 0 ||
                                    request.interval_sec > request.duration_sec)) {
        co_return make_serve_error(http::status::bad_request,
                                   json{{"error", "TWAP duration_sec/interval_sec is invalid"}});
    }

    auto scope_result = account_scope(query.value.account);
    if (!scope_result) {
        co_return std::unexpected(scope_result.error());
    }
    AccountScope scope    = std::move(*scope_result);
    TqApi*       selected = scope.api;
    auto&        tasks    = *scope.tasks;
    selected->get_quote(request.order.instrument_id);

    AlgoOrderRequest algo;
    algo.symbol             = request.order.instrument_id;
    algo.direction          = request.order.direction;
    algo.offset             = request.order.offset;
    algo.volume             = request.order.volume;
    algo.kind               = *kind;
    algo.price_mode         = *price_mode;
    algo.display_volume     = request.display_volume;
    algo.levels             = request.levels;
    algo.price_offset_ticks = request.price_offset_ticks;
    const auto duration_sec = std::clamp<std::uint32_t>(1, request.duration_sec, 86'400);
    algo.duration           = std::chrono::seconds(duration_sec);
    algo.interval =
        std::chrono::seconds(std::clamp<std::uint32_t>(1, request.interval_sec, duration_sec));
    algo.max_children = std::clamp<std::uint32_t>(1, request.max_children, 100'000);

    const auto                     id = fmt::format("algo-{}", ++tasks.seq);
    std::shared_ptr<AlgoOrderTask> task;
    try {
        task = std::make_shared<AlgoOrderTask>(*selected, std::move(algo));
    } catch (const std::exception& error) {
        co_return make_serve_error(http::status::bad_request, json{{"error", error.what()}});
    }
    tasks.algos[id] = task;

    json snapshot       = task->snapshot();
    snapshot["task_id"] = id;
    snapshot["account"] = scope.id;
    co_return json{{"success", true},
                   {"task_id", id},
                   {"account", scope.id},
                   {"algo", std::string(to_string(*kind))},
                   {"snapshot", std::move(snapshot)}};
}

asio::awaitable<ServeResult<json>>
HttpServer::RouteHandlers::algo_delete(std::string task_id, Query<AccountQuery> query) {
    auto scope_result = account_scope(query.value.account);
    if (!scope_result) {
        co_return std::unexpected(scope_result.error());
    }
    AccountScope scope = std::move(*scope_result);
    auto&        tasks = *scope.tasks;
    auto         it    = tasks.algos.find(task_id);
    if (it == tasks.algos.end()) {
        co_return make_serve_error(http::status::not_found,
                                   json{{"error", "algorithm task not found"}});
    }
    it->second->cancel();
    tasks.algos.erase(it);
    co_return json{{"success", true}, {"task_id", task_id}, {"account", scope.id}};
}

asio::awaitable<ServeResult<json>> HttpServer::RouteHandlers::algos(Query<AccountQuery> query) {
    auto scope_result = account_scope(query.value.account);
    if (!scope_result) {
        co_return std::unexpected(scope_result.error());
    }
    AccountScope scope = std::move(*scope_result);
    auto&        tasks = *scope.tasks;
    json         algos = json::array();
    for (const auto& [id, task] : tasks.algos) {
        json snapshot       = task->snapshot();
        snapshot["task_id"] = id;
        snapshot["account"] = scope.id;
        algos.push_back(std::move(snapshot));
    }
    co_return json{{"account", scope.id}, {"algos", std::move(algos)}};
}

asio::awaitable<ServeResult<json>>
HttpServer::RouteHandlers::risk_status(Query<AccountQuery> query) {
    auto selected_result = account_scope(query.value.account);
    if (!selected_result) {
        co_return std::unexpected(selected_result.error());
    }
    TqApi* selected = selected_result->api;
    co_return json{{"rules", selected->risk_manager().size()}};
}

asio::awaitable<ServeResult<json>>
HttpServer::RouteHandlers::risk_clear(Query<AccountQuery> query) {
    auto selected_result = account_scope(query.value.account);
    if (!selected_result) {
        co_return std::unexpected(selected_result.error());
    }
    TqApi* selected = selected_result->api;
    selected->risk_manager().clear();
    co_return json{{"success", true}, {"rules", 0}};
}

asio::awaitable<ServeResult<json>> HttpServer::RouteHandlers::risk_add(Query<AccountQuery> query,
                                                                       RiskRuleRequest request) {
    auto selected_result = account_scope(query.value.account);
    if (!selected_result) {
        co_return std::unexpected(selected_result.error());
    }
    TqApi*                    selected = selected_result->api;
    std::shared_ptr<RiskRule> rule;
    if (request.type == "OPEN_COUNT_LIMIT") {
        rule = std::make_shared<OpenCountsLimitRule>(request.limit, request.symbols);
    } else if (request.type == "OPEN_VOLUME_LIMIT") {
        rule = std::make_shared<OpenVolumesLimitRule>(request.limit, request.symbols);
    } else if (request.type == "ORDER_RATE_LIMIT") {
        rule = std::make_shared<OrderRateLimitRule>(request.limit,
                                                    std::chrono::milliseconds(request.window_ms));
    } else {
        co_return make_serve_error(http::status::bad_request, json{{"error", "unknown risk rule"}});
    }
    selected->risk_manager().add(rule);
    co_return json{
        {"success", true}, {"type", request.type}, {"rules", selected->risk_manager().size()}};
}

} // namespace serve
} // namespace tqsdk
