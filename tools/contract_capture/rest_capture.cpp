#include "rest_capture.h"

#include "tqsdk/adapters/mock/mock_md_gateway.h"
#include "tqsdk/adapters/sim/sim_td_gateway.h"
#include "tqsdk/node/api/tqapi.h"
#include "tqsdk/node/serve/http_server.h"

#include <cstdlib>
#include <optional>

namespace capture {
namespace {

using namespace tqsdk;

namespace beast = boost::beast;
namespace http  = boost::beast::http;

std::string method_name(http::verb method) {
    switch (method) {
    case http::verb::get:
        return "GET";
    case http::verb::post:
        return "POST";
    case http::verb::delete_:
        return "DELETE";
    case http::verb::put:
        return "PUT";
    case http::verb::patch:
        return "PATCH";
    default:
        return "OTHER";
    }
}

asio::awaitable<std::pair<unsigned, json>> request_json(asio::any_io_executor ex,
                                                        uint16_t              port,
                                                        http::verb            method,
                                                        std::string           target,
                                                        const json&           body = json(nullptr),
                                                        const std::string&    raw_body = {}) {
    asio::ip::tcp::resolver resolver(ex);
    beast::tcp_stream       stream(ex);
    const auto              results =
        co_await resolver.async_resolve("127.0.0.1", std::to_string(port), asio::use_awaitable);
    co_await stream.async_connect(results, asio::use_awaitable);

    http::request<http::string_body> request{method, target, 11};
    request.set(http::field::host, "127.0.0.1");
    if (!raw_body.empty()) {
        request.set(http::field::content_type, "application/json");
        request.body() = raw_body;
        request.prepare_payload();
    } else if (!body.is_null()) {
        request.set(http::field::content_type, "application/json");
        request.body() = body.dump();
        request.prepare_payload();
    }
    co_await http::async_write(stream, request, asio::use_awaitable);

    beast::flat_buffer                buffer;
    http::response<http::string_body> response;
    co_await http::async_read(stream, buffer, response, asio::use_awaitable);
    boost::system::error_code ec;
    stream.socket().shutdown(asio::ip::tcp::socket::shutdown_both, ec);

    json parsed = json::object();
    if (!response.body().empty()) {
        parsed = json::parse(response.body(), nullptr, false);
        if (parsed.is_discarded()) {
            parsed = json{{"_raw_body", response.body()}};
        }
    }
    co_return std::pair<unsigned, json>{response.result_int(), std::move(parsed)};
}

struct RestFixture {
    asio::io_context                   io;
    asio::any_io_executor              core_ex;
    MockMdGateway*                     md = nullptr;
    std::unique_ptr<TqApi>             api;
    std::unique_ptr<serve::HttpServer> http;
    uint16_t                           port = 0;

    RestFixture()
        : core_ex(asio::make_strand(io)) {
        auto md_owner = std::make_unique<MockMdGateway>(core_ex);
        md            = md_owner.get();
        auto td       = std::make_unique<SimTdGateway>(core_ex, 1'000'000.0);
        api           = std::make_unique<TqApi>(core_ex, std::move(md_owner), std::move(td));
        api->start();
        http = std::make_unique<serve::HttpServer>(
            api.get(), io.get_executor(), serve::WsOptions{}, core_ex);
        if (!http->listen("127.0.0.1", 0)) {
            throw std::runtime_error("REST fixture failed to listen");
        }
        port = http->port();
    }

    ~RestFixture() { stop(); }

    void stop() {
        if (http) {
            http->stop();
        }
        if (api) {
            api->close();
        }
        drive_for(io, std::chrono::milliseconds(150));
        http.reset();
        api.reset();
        drive_for(io, std::chrono::milliseconds(50));
    }
};

void add_rest_record(std::vector<json>&       records,
                     std::string              case_id,
                     std::string              method,
                     std::string              target,
                     json                     request_body,
                     std::string              raw_request_body,
                     unsigned                 status,
                     json                     body,
                     CompareMode              mode,
                     std::vector<std::string> volatile_paths) {
    json out_body = (mode == CompareMode::Shape) ? shape_of(body) : body;
    if (mode != CompareMode::Shape) {
        mask_volatile(out_body, volatile_paths);
    }
    json record{
        {"case_id", std::move(case_id)},
        {"kind", "rest"},
        {"method", std::move(method)},
        {"path", std::move(target)},
        {"request_body", std::move(request_body)},
        {"status", status},
        {"body", std::move(out_body)},
        {"compare", compare_mode_name(mode)},
        {"volatile_paths", volatile_paths},
    };
    if (!raw_request_body.empty()) {
        record["request_body_raw"] = std::move(raw_request_body);
    }
    records.push_back(std::move(record));
}

asio::awaitable<void> capture_request(RestFixture&             fixture,
                                      std::vector<json>&       records,
                                      std::string              case_id,
                                      http::verb               method,
                                      std::string              target,
                                      json                     body,
                                      std::string              raw_body,
                                      CompareMode              mode,
                                      std::vector<std::string> volatile_paths = {}) {
    auto [status, response] = co_await request_json(
        fixture.io.get_executor(), fixture.port, method, target, body, raw_body);
    add_rest_record(records,
                    std::move(case_id),
                    method_name(method),
                    std::move(target),
                    std::move(body),
                    std::move(raw_body),
                    status,
                    std::move(response),
                    mode,
                    std::move(volatile_paths));
}

asio::awaitable<void> get_case(RestFixture&             fixture,
                               std::vector<json>&       records,
                               std::string              case_id,
                               std::string              target,
                               CompareMode              mode,
                               std::vector<std::string> volatile_paths = {}) {
    co_await capture_request(fixture,
                             records,
                             std::move(case_id),
                             http::verb::get,
                             std::move(target),
                             nullptr,
                             {},
                             mode,
                             std::move(volatile_paths));
}

asio::awaitable<void> post_case(RestFixture&             fixture,
                                std::vector<json>&       records,
                                std::string              case_id,
                                std::string              target,
                                json                     body,
                                CompareMode              mode,
                                std::vector<std::string> volatile_paths = {}) {
    co_await capture_request(fixture,
                             records,
                             std::move(case_id),
                             http::verb::post,
                             std::move(target),
                             std::move(body),
                             {},
                             mode,
                             std::move(volatile_paths));
}

asio::awaitable<void> post_raw_case(RestFixture&             fixture,
                                    std::vector<json>&       records,
                                    std::string              case_id,
                                    std::string              target,
                                    std::string              raw_body,
                                    CompareMode              mode,
                                    std::vector<std::string> volatile_paths = {}) {
    co_await capture_request(fixture,
                             records,
                             std::move(case_id),
                             http::verb::post,
                             std::move(target),
                             nullptr,
                             std::move(raw_body),
                             mode,
                             std::move(volatile_paths));
}

asio::awaitable<void> delete_case(RestFixture&             fixture,
                                  std::vector<json>&       records,
                                  std::string              case_id,
                                  std::string              target,
                                  CompareMode              mode,
                                  std::vector<std::string> volatile_paths = {}) {
    co_await capture_request(fixture,
                             records,
                             std::move(case_id),
                             http::verb::delete_,
                             std::move(target),
                             nullptr,
                             {},
                             mode,
                             std::move(volatile_paths));
}

json injected_quote() {
    return json{{"quotes",
                 {{"SHFE.rb2701",
                   {{"datetime", "2023-11-14 22:13:20.000000"},
                    {"last_price", 3800.0},
                    {"volume", 42},
                    {"bid_price1", 3799.0},
                    {"ask_price1", 3801.0},
                    {"bid_volume1", 7},
                    {"ask_volume1", 9},
                    {"highest", 3805.0},
                    {"lowest", 3795.0},
                    {"open", 3798.0},
                    {"pre_close", 3790.0},
                    {"open_interest", 1000.0},
                    {"turnover", 123456.0},
                    {"volume_multiple", 10},
                    {"price_tick", 1.0},
                    {"price_decs", 0},
                    {"margin", 3800.0},
                    {"commission", 3.8}}}}}};
}

json insert_order_body() {
    return json{
        {"instrument_id", "SHFE.rb2701"},
        {"exchange_id", "SHFE"},
        {"direction", "BUY"},
        {"offset", "OPEN"},
        {"price_type", "LIMIT"},
        {"limit_price", 3800.0},
        {"time_cond", "GFD"},
        {"volume_cond", "ANY"},
        {"advanced", "NONE"},
        {"offset_leg2", ""},
        {"volume", 1},
        {"min_volume", 0},
    };
}

asio::awaitable<void> run_rest_flow(RestFixture& fixture, std::vector<json>& records) {
    // Baseline before any market data: md is present but not ready.
    co_await get_case(fixture, records, "rest.healthz", "/healthz", CompareMode::Exact);
    co_await get_case(fixture, records, "rest.accounts", "/accounts", CompareMode::Exact);
    co_await get_case(fixture, records, "rest.readyz.not_ready", "/readyz", CompareMode::Exact);
    co_await get_case(
        fixture, records, "rest.quote.placeholder", "/quote/SHFE.rb2701", CompareMode::Exact);
    co_await get_case(fixture,
                      records,
                      "rest.quotes.placeholder",
                      "/quotes?symbols=SHFE.rb2701,DCE.i2701",
                      CompareMode::Exact);
    co_await get_case(
        fixture, records, "rest.ticks.empty", "/ticks/SHFE.rb2701", CompareMode::Exact);

    // Deterministic market-data injection. The placeholder quote subscription
    // above ensures the diff has a target entity.
    fixture.md->inject(injected_quote());
    for (int attempt = 0; attempt < 200 && !fixture.api->ready(); ++attempt) {
        asio::steady_timer timer(fixture.core_ex);
        timer.expires_after(std::chrono::milliseconds(10));
        co_await timer.async_wait(asio::use_awaitable);
    }
    if (!fixture.api->ready()) {
        throw std::runtime_error("TqApi did not become ready after injected quote");
    }

    co_await get_case(fixture, records, "rest.readyz.ready", "/readyz", CompareMode::Exact);
    co_await get_case(fixture, records, "rest.accounts.ready", "/accounts", CompareMode::Exact);
    co_await get_case(fixture, records, "rest.metrics.shape", "/metrics", CompareMode::Shape);
    co_await get_case(fixture, records, "rest.quote", "/quote/SHFE.rb2701", CompareMode::Exact);
    co_await get_case(fixture,
                      records,
                      "rest.quotes",
                      "/quotes?symbols=SHFE.rb2701,DCE.i2701",
                      CompareMode::Exact);
    co_await get_case(fixture, records, "rest.account", "/account", CompareMode::Exact);
    co_await get_case(fixture, records, "rest.orders", "/orders", CompareMode::Exact);
    co_await get_case(fixture, records, "rest.trades", "/trades", CompareMode::Exact);
    co_await get_case(fixture, records, "rest.positions", "/positions", CompareMode::Exact);
    co_await get_case(
        fixture, records, "rest.trading_snapshot", "/trading-snapshot", CompareMode::Exact);
    co_await get_case(fixture, records, "rest.portfolio", "/portfolio", CompareMode::Exact);
    co_await get_case(fixture, records, "rest.ticks", "/ticks/SHFE.rb2701", CompareMode::Exact);
    co_await get_case(
        fixture, records, "rest.kline_cache_status", "/kline-cache/status", CompareMode::Exact);
    co_await get_case(
        fixture, records, "rest.tick_cache_status", "/tick-cache/status", CompareMode::Exact);
    co_await get_case(fixture, records, "rest.tasks.empty", "/tasks", CompareMode::Exact);
    co_await get_case(fixture, records, "rest.algos.empty", "/algos", CompareMode::Exact);
    co_await get_case(
        fixture, records, "rest.risk_status.empty", "/risk/status", CompareMode::Exact);
    co_await get_case(
        fixture, records, "rest.trading_status.shape", "/trading-status", CompareMode::Shape);
    co_await get_case(
        fixture, records, "rest.holiday_status", "/holiday/status", CompareMode::Exact);
    co_await get_case(
        fixture, records, "rest.catalog_status.not_ready", "/catalog/status", CompareMode::Shape);
    co_await get_case(fixture,
                      records,
                      "rest.catalog_instruments.not_ready",
                      "/catalog/instruments",
                      CompareMode::Shape);
    co_await get_case(fixture,
                      records,
                      "rest.catalog_instrument.not_ready",
                      "/catalog/instruments/SHFE.rb2701",
                      CompareMode::Shape);
    co_await get_case(fixture,
                      records,
                      "rest.option_chain.not_ready",
                      "/catalog/option-chain/SHFE.rb2701",
                      CompareMode::Shape);
    co_await get_case(fixture,
                      records,
                      "rest.option_analytics.not_ready",
                      "/option/analytics/SHFE.rb2701",
                      CompareMode::Shape);
    co_await get_case(fixture,
                      records,
                      "rest.settlement.not_supported",
                      "/settlement?account=default",
                      CompareMode::Shape);
    co_await get_case(fixture,
                      records,
                      "rest.transfer_limits",
                      "/transfer/limits?account=default",
                      CompareMode::Exact);
    co_await get_case(
        fixture, records, "rest.unknown_route", "/definitely-not-a-route", CompareMode::Shape);
    co_await get_case(fixture,
                      records,
                      "rest.account.single_account_ignores_unknown_id",
                      "/account?account=missing",
                      CompareMode::Exact);

    // Request-level validation and deterministic in-memory mutations.
    co_await post_case(
        fixture, records, "rest.order.missing_body", "/order", json::object(), CompareMode::Shape);
    co_await post_raw_case(
        fixture, records, "rest.order.invalid_json", "/order", "{", CompareMode::Shape);
    co_await post_case(fixture,
                       records,
                       "rest.pre_insert",
                       "/pre-insert",
                       insert_order_body(),
                       CompareMode::Exact);
    co_await post_case(
        fixture,
        records,
        "rest.risk_add",
        "/risk/rules",
        json{{"type", "OPEN_COUNT_LIMIT"}, {"limit", 1}, {"symbols", {"SHFE.rb2701"}}},
        CompareMode::Exact);
    co_await get_case(fixture, records, "rest.risk_status.one", "/risk/status", CompareMode::Exact);
    co_await delete_case(fixture, records, "rest.risk_clear", "/risk/rules", CompareMode::Exact);
    co_await post_case(fixture,
                       records,
                       "rest.task_target.create",
                       "/task/target",
                       json{{"symbol", "SHFE.rb2701"}, {"target_volume", 0}, {"mode", "ACTIVE"}},
                       CompareMode::Exact);
    co_await get_case(fixture, records, "rest.tasks.one", "/tasks", CompareMode::Exact);
    co_await delete_case(
        fixture, records, "rest.task_target.delete", "/task/target/target-1", CompareMode::Exact);
    co_await post_case(fixture,
                       records,
                       "rest.cancel_all.empty",
                       "/orders/cancel-all",
                       json::object(),
                       CompareMode::Exact);
    co_await post_case(fixture,
                       records,
                       "rest.flatten.empty",
                       "/positions/flatten",
                       json{{"symbol", ""}},
                       CompareMode::Exact);
}

} // namespace

bool capture_rest(std::vector<json>& records, std::string& error) {
    // These env variables deliberately influence /transfer/limits. The corpus
    // freezes the unset (0/0/0) behavior, not a developer's shell.
    ::unsetenv("TQSDK_TRANSFER_MAX_AMOUNT");
    ::unsetenv("TQSDK_TRANSFER_DAILY_LIMIT");
    try {
        RestFixture fixture;
        if (!run_coroutine(
                fixture.io,
                [&]() -> asio::awaitable<void> { co_await run_rest_flow(fixture, records); },
                std::chrono::seconds(30),
                error)) {
            return false;
        }
        return true;
    } catch (const std::exception& e) {
        error = fmt::format("REST capture failed: {}", e.what());
        return false;
    }
}

} // namespace capture
