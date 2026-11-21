#include "tqsdk/base/pch.h"

#include "tqsdk/adapters/mock/mock_md_gateway.h"
#include "tqsdk/adapters/mock/mock_td_gateway.h"
#include "tqsdk/node/api/tqapi.h"
#include "tqsdk/node/trading/trading_operations.h"

#include "support/test_helpers.h"

namespace {

using namespace tqsdk;

struct OpsFixture {
    asio::io_context       ctx;
    MockMdGateway*         md = nullptr;
    MockTdGateway*         td = nullptr;
    std::unique_ptr<TqApi> api;

    OpsFixture() {
        auto md_owner = std::make_unique<MockMdGateway>(ctx.get_executor());
        auto td_owner = std::make_unique<MockTdGateway>(ctx.get_executor());
        md            = md_owner.get();
        td            = td_owner.get();
        api = std::make_unique<TqApi>(ctx.get_executor(), std::move(md_owner), std::move(td_owner));
        api->start();

        auto& quote                = api->data().quotes.get_or_create("SHFE.rb2701");
        quote.instrument_id        = "SHFE.rb2701";
        quote.last_price           = 3800.0;
        quote.bid_price1           = 3799.0;
        quote.ask_price1           = 3801.0;
        quote.price_tick           = 1.0;
        quote.volume_multiple      = 10;
        quote.margin               = 380.0;
        quote.commission           = 2.0;
        auto& account              = api->get_account();
        account.available          = 10'000.0;
        auto& position             = api->data().positions.get_or_create("SHFE.rb2701");
        position.instrument_id     = "SHFE.rb2701";
        position.volume_long       = 2;
        position.volume_long_today = 2;
    }

    ~OpsFixture() {
        api->close();
        test::pump(ctx, 50);
    }
};

InsertOrderReq open_request() {
    InsertOrderReq req;
    req.instrument_id = "SHFE.rb2701";
    req.direction     = Direction::BUY;
    req.offset        = Offset::OPEN;
    req.price_type    = PriceType::LIMIT;
    req.limit_price   = 3801.0;
    req.volume        = 2;
    return req;
}

} // namespace

TEST(TradingOperations, PreInsertChecksMarginAndVolume) {
    OpsFixture f;
    const auto check = f.api->pre_insert_order(open_request());
    ASSERT_TRUE(check.ok) << check.error;
    EXPECT_DOUBLE_EQ(check.margin_per_lot, 380.0);
    EXPECT_DOUBLE_EQ(check.margin, 760.0);
    EXPECT_DOUBLE_EQ(check.commission, 4.0);
    EXPECT_EQ(check.max_volume, 26u); // floor(10000 / 382)
}

TEST(TradingOperations, FlattenRollAndReverseCreateOrders) {
    OpsFixture         f;
    BatchTradingResult flatten;
    BatchTradingResult roll;
    BatchTradingResult reverse;
    test::run_coro(f.ctx, [&]() -> asio::awaitable<void> {
        flatten = co_await f.api->flatten_positions("SHFE.rb2701");
        roll = co_await f.api->roll_position(RollPositionRequest{"SHFE.rb2701", "SHFE.rb2701", 1});
        reverse = co_await f.api->reverse_position(ReversePositionRequest{"SHFE.rb2701"});
        co_return;
    }());
    EXPECT_TRUE(flatten.success);
    EXPECT_EQ(flatten.order_ids.size(), 1u);
    EXPECT_TRUE(roll.success);
    EXPECT_EQ(roll.order_ids.size(), 2u);
    EXPECT_TRUE(reverse.success);
    EXPECT_EQ(reverse.order_ids.size(), 2u);
}

TEST(TradingOperations, CancelAllOnlyCancelsAliveOrders) {
    OpsFixture f;
    auto&      alive = f.api->data().orders.get_or_create("alive");
    alive.order_id   = "alive";
    alive.status     = OrderStatus::ALIVE;
    alive.is_dead    = false;
    auto& dead       = f.api->data().orders.get_or_create("dead");
    dead.order_id    = "dead";
    dead.status      = OrderStatus::FINISHED;
    dead.is_dead     = true;

    BatchTradingResult result;
    test::run_coro(f.ctx, [&]() -> asio::awaitable<void> {
        result = co_await f.api->cancel_all_orders();
        co_return;
    }());
    ASSERT_TRUE(result.success);
    ASSERT_EQ(result.order_ids.size(), 1u);
    EXPECT_EQ(result.order_ids.front(), "alive");
}
