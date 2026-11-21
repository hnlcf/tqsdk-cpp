#include "tqsdk/base/pch.h"

#include "tqsdk/adapters/sim/sim_td_gateway.h"
#include "tqsdk/node/api/tqapi.h"
#include "tqsdk/node/trading/algo_tasks.h"

#include "support/test_helpers.h"

#include <gtest/gtest.h>

namespace {

using namespace tqsdk;

struct SimFixture {
    asio::io_context       ctx;
    SimTdGateway*          sim = nullptr;
    std::unique_ptr<TqApi> api;
    bool                   done = false;
    std::exception_ptr     error;

    explicit SimFixture(double balance = 1'000'000.0) {
        auto td_owner = std::make_unique<SimTdGateway>(ctx.get_executor(), balance);
        sim           = td_owner.get();
        ContractSpec spec;
        spec.volume_multiple    = 10.0;
        spec.price_tick         = 1.0;
        spec.margin_rate        = 0.1;
        spec.commission_per_lot = 2.0;
        sim->set_contract_spec("SHFE.rb2610", spec);
        api = std::make_unique<TqApi>(ctx.get_executor(), nullptr, std::move(td_owner));
        api->start();
        auto& quote      = api->data().quotes.get_or_create("SHFE.rb2610");
        quote.bid_price1 = 3799.0;
        quote.ask_price1 = 3800.0;
        quote.last_price = 3800.0;
        quote.price_tick = 1.0;
        sim->on_tick("SHFE.rb2610", 3800.0);
    }

    ~SimFixture() {
        if (api) {
            api->close();
            ctx.run();
        }
    }

    void run_until(std::function<bool()> condition, int ms = 2'000) {
        done  = false;
        error = nullptr;
        asio::co_spawn(
            ctx,
            [this, condition = std::move(condition)]() -> asio::awaitable<void> {
                for (int i = 0; i < 400 && !condition(); ++i) {
                    if (!co_await api->wait_update()) {
                        break;
                    }
                }
            },
            [this](std::exception_ptr ep) {
                error = ep;
                done  = true;
            });
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(ms);
        while (!done && std::chrono::steady_clock::now() < deadline) {
            test::pump(ctx, 5);
        }
        ASSERT_TRUE(done) << "algorithm task coroutine did not complete";
        if (error) {
            std::rethrow_exception(error);
        }
    }
};

AlgoOrderRequest base_request(AlgoKind kind, std::uint64_t volume) {
    AlgoOrderRequest request;
    request.symbol         = "SHFE.rb2610";
    request.direction      = Direction::BUY;
    request.offset         = Offset::OPEN;
    request.volume         = volume;
    request.kind           = kind;
    request.price_mode     = AlgoPriceMode::ACTIVE;
    request.display_volume = 2;
    request.max_children   = 50;
    return request;
}

TEST(AlgoTasks, IcebergSplitsVolumeIntoDisplayChunks) {
    SimFixture       fixture;
    AlgoOrderRequest request = base_request(AlgoKind::ICEBERG, 5);
    AlgoOrderTask    task(*fixture.api, request);
    fixture.run_until([&] { return !task.active(); });

    const auto snapshot = task.snapshot();
    EXPECT_EQ(snapshot.status, AlgoStatus::COMPLETED);
    EXPECT_EQ(snapshot.filled_volume, 5u);
    EXPECT_EQ(snapshot.target_volume, 5u);
    EXPECT_GE(snapshot.children_sent, 3u);
    EXPECT_EQ(fixture.api->data().positions.get_or_create("SHFE.rb2610").volume_long, 5u);
}

TEST(AlgoTasks, IcebergRepricesWhenQuoteMoves) {
    SimFixture       fixture;
    AlgoOrderRequest request = base_request(AlgoKind::ICEBERG, 5);
    request.price_mode       = AlgoPriceMode::PASSIVE;
    request.display_volume   = 1;
    AlgoOrderTask task(*fixture.api, request);
    fixture.run_until([&] { return task.snapshot().active_children == 1; });

    auto& quote      = fixture.api->data().quotes.get_or_create("SHFE.rb2610");
    quote.bid_price1 = 3805.0;
    quote.ask_price1 = 3806.0;
    quote.last_price = 3805.0;
    fixture.sim->on_tick("SHFE.rb2610", 3805.0);
    fixture.api->notify_update();
    fixture.run_until([&] { return !task.active(); }, 3'000);

    const auto snapshot = task.snapshot();
    EXPECT_EQ(snapshot.status, AlgoStatus::COMPLETED);
    EXPECT_EQ(snapshot.filled_volume, 5u);
    EXPECT_GE(snapshot.children_sent, 2u);
    EXPECT_EQ(fixture.api->data().positions.get_or_create("SHFE.rb2610").volume_long, 5u);
}

TEST(AlgoTasks, EnhancedIcebergKeepsConfiguredConcurrentLevels) {
    SimFixture       fixture;
    AlgoOrderRequest request = base_request(AlgoKind::ENHANCED_ICEBERG, 10);
    request.price_mode       = AlgoPriceMode::PASSIVE;
    request.display_volume   = 1;
    request.levels           = 3;
    AlgoOrderTask task(*fixture.api, request);
    fixture.run_until([&] { return task.snapshot().active_children == 3; });

    test::pump(fixture.ctx, 100);
    const auto snapshot = task.snapshot();
    EXPECT_EQ(snapshot.active_children, 3u);
    EXPECT_EQ(snapshot.active_volume, 3u);
    EXPECT_EQ(snapshot.children_sent, 3u);
    task.cancel();
    EXPECT_FALSE(task.active());
    EXPECT_EQ(task.snapshot().status, AlgoStatus::CANCELLED);
}

TEST(AlgoTasks, TwapPacesChildrenAndFinishesAllVolume) {
    SimFixture       fixture;
    AlgoOrderRequest request = base_request(AlgoKind::TWAP, 6);
    request.display_volume   = 2;
    request.duration         = std::chrono::milliseconds(300);
    request.interval         = std::chrono::milliseconds(50);
    AlgoOrderTask task(*fixture.api, request);

    EXPECT_EQ(task.snapshot().children_sent, 0u);
    fixture.run_until([&] { return !task.active(); }, 5'000);
    const auto snapshot = task.snapshot();
    EXPECT_EQ(snapshot.status, AlgoStatus::COMPLETED);
    EXPECT_EQ(snapshot.filled_volume, 6u);
    EXPECT_GE(snapshot.children_sent, 3u);
}

} // namespace
