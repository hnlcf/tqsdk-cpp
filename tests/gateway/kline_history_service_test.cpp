#include "tqsdk/base/pch.h"

#include "tqsdk/gateway/kline_history_service.h"

namespace asio = boost::asio;

namespace {

class FakeHistoryMd : public tqsdk::MarketDataGateway {
public:
    explicit FakeHistoryMd(asio::any_io_executor ex)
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
        (void)duration_ns;
        (void)limit;
        saw_symbol    = symbol;
        saw_before_ns = before_ns;
        tqsdk::KlineHistoryPage page;
        tqsdk::KlineBar         bar;
        bar.datetime = before_ns - 60;
        bar.open = bar.high = bar.low = bar.close = 123.0;
        page.bars.push_back(bar);
        page.has_more = true;
        page.source   = "fake";
        co_return page;
    }

    std::string saw_symbol;
    int64_t     saw_before_ns = 0;

private:
    tqsdk::Channel<tqsdk::MarketDataEvent> ch_;
};

TEST(KlineHistoryService, EncodesBarsAndMoreFlag) {
    asio::io_context           io;
    FakeHistoryMd              md(io.get_executor());
    tqsdk::KlineHistoryService service(&md);

    tqsdk::ipc::ServiceRequest request;
    request.rid     = 42;
    request.service = "md_history";
    request.method  = "fetch";
    request.params  = nlohmann::json{
        {"symbol", "KQ.m@SHFE.rb"},
        {"duration_ns", 60'000'000'000LL},
        {"before_ns", 1'000'000},
        {"limit", 2},
    };

    auto response = asio::co_spawn(io, service.handle(request), asio::use_future);
    io.run();
    const auto result = response.get();

    EXPECT_TRUE(result.ok);
    EXPECT_EQ(result.rid, 42u);
    EXPECT_EQ(md.saw_symbol, "KQ.m@SHFE.rb");
    EXPECT_EQ(md.saw_before_ns, 1'000'000);
    ASSERT_TRUE(result.result["bars"].is_array());
    ASSERT_EQ(result.result["bars"].size(), 1u);
    EXPECT_EQ(result.result["bars"][0]["close"], 123.0);
    EXPECT_TRUE(result.result["has_more"].get<bool>());
    EXPECT_EQ(result.result["source"], "fake");
}

TEST(KlineHistoryService, RejectsUnknownMethodAndMissingGateway) {
    asio::io_context           io;
    FakeHistoryMd              md(io.get_executor());
    tqsdk::ipc::ServiceRequest request;
    request.service = "md_history";
    request.method  = "unknown";

    tqsdk::KlineHistoryService service(&md);
    auto response = asio::co_spawn(io, service.handle(request), asio::use_future);
    io.run();
    auto result = response.get();
    EXPECT_FALSE(result.ok);
    EXPECT_NE(result.error.find("unsupported md_history method"), std::string::npos);

    io.restart();
    tqsdk::KlineHistoryService no_gateway(nullptr);
    request.method = "fetch";
    auto missing   = asio::co_spawn(io, no_gateway.handle(request), asio::use_future);
    io.run();
    auto missing_result = missing.get();
    EXPECT_FALSE(missing_result.ok);
    EXPECT_NE(missing_result.error.find("no market-data gateway"), std::string::npos);
}

} // namespace
