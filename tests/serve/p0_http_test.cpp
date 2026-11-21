#include "tqsdk/base/pch.h"

#include "tqsdk/adapters/sim/sim_td_gateway.h"
#include "tqsdk/node/api/tqapi.h"
#include "tqsdk/node/serve/http_server.h"

namespace asio  = boost::asio;
namespace beast = boost::beast;
namespace http  = boost::beast::http;
using tcp       = asio::ip::tcp;
using json      = nlohmann::json;

namespace {

asio::awaitable<std::pair<unsigned, json>> request_json(asio::any_io_executor ex,
                                                        std::uint16_t         port,
                                                        http::verb            method,
                                                        std::string           target,
                                                        json                  body = nullptr) {
    tcp::resolver     resolver(ex);
    beast::tcp_stream stream(ex);
    const auto        results =
        co_await resolver.async_resolve("127.0.0.1", std::to_string(port), asio::use_awaitable);
    co_await stream.async_connect(results, asio::use_awaitable);

    http::request<http::string_body> req{method, target, 11};
    req.set(http::field::host, "127.0.0.1");
    if (!body.is_null()) {
        req.set(http::field::content_type, "application/json");
        req.body() = body.dump();
        req.prepare_payload();
    }
    co_await http::async_write(stream, req, asio::use_awaitable);

    beast::flat_buffer                buffer;
    http::response<http::string_body> res;
    co_await http::async_read(stream, buffer, res, asio::use_awaitable);
    stream.socket().shutdown(tcp::socket::shutdown_both);
    co_return std::pair<unsigned, json>{res.result_int(), json::parse(res.body())};
}

/// 只实现历史 K 线查询的最小行情网关，用于验证 HTTP 分页协议。
class HistoryOnlyMdGateway : public tqsdk::MarketDataGateway {
public:
    explicit HistoryOnlyMdGateway(asio::any_io_executor ex)
        : ch_(ex) {}

    asio::awaitable<void> start() override { co_return; }
    asio::awaitable<void> stop() override {
        ch_.close();
        co_return;
    }
    asio::awaitable<void> subscribe(const std::vector<std::string>&) override { co_return; }
    tqsdk::Channel<tqsdk::MarketDataEvent>& output() override { return ch_; }

    asio::awaitable<tqsdk::KlineHistoryResult> fetch_kline_history(const std::string& symbol,
                                                                   int64_t            duration_ns,
                                                                   int64_t            before_ns,
                                                                   int limit) override {
        ++calls;
        last_symbol      = symbol;
        last_duration_ns = duration_ns;
        last_before_ns   = before_ns;
        last_limit       = limit;
        tqsdk::KlineHistoryPage page;
        for (int i = 0; i < limit; ++i) {
            tqsdk::KlineBar bar;
            bar.datetime = before_ns - static_cast<int64_t>(limit - i) * 1'000;
            bar.open = bar.high = bar.low = bar.close = 100.0 + i;
            bar.volume                                = 10;
            bar.open_oi = bar.close_oi = 20;
            page.bars.push_back(bar);
        }
        page.has_more = true;
        page.source   = "fake-history";
        co_return page;
    }

    int         calls = 0;
    std::string last_symbol;
    int64_t     last_duration_ns = 0;
    int64_t     last_before_ns   = 0;
    int         last_limit       = 0;

private:
    tqsdk::Channel<tqsdk::MarketDataEvent> ch_;
};

} // namespace

TEST(P0Http, RiskAndTaskRoutesAreWired) {
    asio::io_context io;
    auto             core_ex = asio::make_strand(io);

    auto         td = std::make_unique<tqsdk::SimTdGateway>(core_ex, 1'000'000.0);
    tqsdk::TqApi api(core_ex, nullptr, std::move(td));
    api.start();

    tqsdk::serve::HttpServer server(&api, io.get_executor(), {}, core_ex);
    ASSERT_TRUE(server.listen("127.0.0.1", 0));
    const auto port = server.port();

    unsigned    risk_status = 0;
    unsigned    task_create = 0;
    unsigned    tasks_list  = 0;
    json        task_body;
    json        task_list;
    std::string task_id;

    asio::co_spawn(
        io,
        [&]() -> asio::awaitable<void> {
            {
                auto [status, body] = co_await request_json(
                    io.get_executor(),
                    port,
                    http::verb::post,
                    "/risk/rules",
                    json{{"type", "OPEN_COUNT_LIMIT"}, {"limit", 1}, {"symbols", {"SHFE.rb2701"}}});
                risk_status = status;
                EXPECT_EQ(body["success"], true);
            }
            {
                auto [status, body] =
                    co_await request_json(io.get_executor(), port, http::verb::get, "/risk/status");
                EXPECT_EQ(status, 200u);
                EXPECT_EQ(body["rules"], 1);
            }
            {
                auto [status, body] = co_await request_json(
                    io.get_executor(), port, http::verb::delete_, "/risk/rules");
                EXPECT_EQ(status, 200u);
                EXPECT_EQ(body["rules"], 0);
            }
            {
                auto [status, body] = co_await request_json(
                    io.get_executor(),
                    port,
                    http::verb::post,
                    "/task/target",
                    json{{"symbol", "SHFE.rb2701"}, {"target_volume", 0}, {"mode", "ACTIVE"}});
                task_create = status;
                task_body   = body;
                task_id     = body.value("task_id", std::string{});
            }
            {
                auto [status, body] =
                    co_await request_json(io.get_executor(), port, http::verb::get, "/tasks");
                tasks_list = status;
                task_list  = body;
            }
            co_return;
        },
        [&](std::exception_ptr ep) {
            if (ep) {
                std::rethrow_exception(ep);
            }
            io.stop();
        });
    io.run();

    EXPECT_EQ(risk_status, 200u);
    EXPECT_EQ(task_create, 200u);
    EXPECT_TRUE(task_body["success"]);
    ASSERT_FALSE(task_id.empty());
    EXPECT_EQ(tasks_list, 200u);
    ASSERT_TRUE(task_list["targets"].is_array());
    EXPECT_EQ(task_list["targets"].size(), 1u);
    EXPECT_EQ(task_list["targets"][0]["task_id"], task_id);

    io.restart();
    server.stop();
    api.close();
    io.run_for(std::chrono::milliseconds(100));
}

TEST(AlgoHttp, CreatesListsAndCancelsAlgorithmTask) {
    asio::io_context io;
    auto             core_ex = asio::make_strand(io);

    auto         td = std::make_unique<tqsdk::SimTdGateway>(core_ex, 1'000'000.0);
    tqsdk::TqApi api(core_ex, nullptr, std::move(td));
    api.start();

    tqsdk::serve::HttpServer server(&api, io.get_executor(), {}, core_ex);
    ASSERT_TRUE(server.listen("127.0.0.1", 0));
    const auto port = server.port();

    unsigned invalid_status = 0;
    unsigned create_status  = 0;
    unsigned list_status    = 0;
    unsigned tasks_status   = 0;
    unsigned cancel_status  = 0;
    json     create_body;
    json     list_body;
    json     tasks_body;

    asio::co_spawn(
        io,
        [&]() -> asio::awaitable<void> {
            {
                auto [status, body] = co_await request_json(
                    io.get_executor(),
                    port,
                    http::verb::post,
                    "/algo",
                    json{{"order", json{{"instrument_id", ""}, {"volume", 1}}},
                         {"algo", "ICEBERG"}});
                invalid_status = status;
                EXPECT_EQ(body["error"].is_string(), true);
            }
            {
                auto [status, body] =
                    co_await request_json(io.get_executor(),
                                          port,
                                          http::verb::post,
                                          "/algo",
                                          json{{"order",
                                                json{{"instrument_id", "SHFE.rb2701"},
                                                     {"direction", "BUY"},
                                                     {"offset", "OPEN"},
                                                     {"price_type", "LIMIT"},
                                                     {"volume", 5}}},
                                               {"algo", "ENHANCED_ICEBERG"},
                                               {"price_mode", "PASSIVE"},
                                               {"display_volume", 1},
                                               {"levels", 2}});
                create_status = status;
                create_body   = body;
            }
            {
                auto [status, body] =
                    co_await request_json(io.get_executor(), port, http::verb::get, "/algos");
                list_status = status;
                list_body   = body;
            }
            {
                auto [status, body] =
                    co_await request_json(io.get_executor(), port, http::verb::get, "/tasks");
                tasks_status = status;
                tasks_body   = body;
            }
            {
                const auto task_id  = create_body.value("task_id", std::string{});
                auto [status, body] = co_await request_json(
                    io.get_executor(), port, http::verb::delete_, "/algo/" + task_id);
                cancel_status = status;
                EXPECT_EQ(body["success"], true);
            }
            co_return;
        },
        [&](std::exception_ptr ep) {
            if (ep) {
                std::rethrow_exception(ep);
            }
            io.stop();
        });
    io.run();

    EXPECT_EQ(invalid_status, 400u);
    EXPECT_EQ(create_status, 200u);
    EXPECT_TRUE(create_body["success"]);
    EXPECT_EQ(create_body["algo"], "ENHANCED_ICEBERG");
    ASSERT_FALSE(create_body.value("task_id", std::string{}).empty());
    EXPECT_EQ(list_status, 200u);
    ASSERT_TRUE(list_body["algos"].is_array());
    EXPECT_EQ(list_body["algos"].size(), 1u);
    EXPECT_EQ(list_body["algos"][0]["algo"], "ENHANCED_ICEBERG");
    EXPECT_EQ(tasks_status, 200u);
    ASSERT_TRUE(tasks_body["algos"].is_array());
    EXPECT_EQ(tasks_body["algos"].size(), 1u);
    EXPECT_EQ(cancel_status, 200u);

    io.restart();
    server.stop();
    api.close();
    io.run_for(std::chrono::milliseconds(100));
}

TEST(KlineHttp, HistoryPaginationForwardsCursorAndLimit) {
    asio::io_context io;
    auto             core_ex = asio::make_strand(io);

    auto                  md_owner = std::make_unique<HistoryOnlyMdGateway>(core_ex);
    HistoryOnlyMdGateway* md       = md_owner.get();
    tqsdk::TqApi          api(core_ex, std::move(md_owner), nullptr);
    api.start();

    tqsdk::serve::HttpServer server(&api, io.get_executor(), {}, core_ex);
    ASSERT_TRUE(server.listen("127.0.0.1", 0));
    const auto port = server.port();

    unsigned history_status = 0;
    json     history_body;
    unsigned bad_status      = 0;
    unsigned adjusted_status = 0;

    asio::co_spawn(
        io,
        [&]() -> asio::awaitable<void> {
            {
                auto [status, body] =
                    co_await request_json(io.get_executor(),
                                          port,
                                          http::verb::get,
                                          "/kline/SHFE.rb2701/60000000000?before=1000000&limit=2");
                history_status = status;
                history_body   = body;
            }
            {
                auto [status, _] = co_await request_json(
                    io.get_executor(),
                    port,
                    http::verb::get,
                    "/kline/SHFE.rb2701/60000000000?before=not-a-number&limit=2");
                bad_status = status;
            }
            {
                auto [status, _] = co_await request_json(
                    io.get_executor(),
                    port,
                    http::verb::get,
                    "/kline/KQ.m@SHFE.rb/86400000000000?before=1000000&limit=2&adjust=forward");
                adjusted_status = status;
            }
            io.stop();
        },
        [&](std::exception_ptr ep) {
            if (ep) {
                std::rethrow_exception(ep);
            }
            io.stop();
        });
    io.run();

    EXPECT_EQ(history_status, 200u);
    ASSERT_TRUE(history_body["bars"].is_array());
    EXPECT_EQ(history_body["bars"].size(), 2u);
    EXPECT_EQ(history_body["has_more"], true);
    EXPECT_EQ(history_body["source"], "fake-history");
    EXPECT_EQ(history_body["next_before"], 998000);
    EXPECT_EQ(md->last_symbol, "SHFE.rb2701");
    EXPECT_EQ(md->last_duration_ns, 60'000'000'000LL);
    EXPECT_EQ(md->last_before_ns, 1'000'000);
    EXPECT_EQ(md->last_limit, 2);
    EXPECT_EQ(md->calls, 1);
    EXPECT_EQ(bad_status, 400u);
    EXPECT_EQ(adjusted_status, 400u);

    io.restart();
    server.stop();
    api.close();
    io.run_for(std::chrono::milliseconds(100));
}
