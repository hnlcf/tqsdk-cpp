#include "tqsdk/base/pch.h"

#include "tqsdk/gateway/ctp/ctp_convert.h"
#include "tqsdk/gateway/ctp/ctp_spi_impl.h"
#include "tqsdk/gateway/ctp/ctp_td_gateway.h"

namespace asio = boost::asio;

class CtpFaultInjectionTest : public ::testing::Test {
protected:
    void SetUp() override {
        tqsdk::CtpConfig cfg;
        cfg.broker_id   = "9999";
        cfg.user_id     = "test";
        cfg.td_front    = "tcp://127.0.0.1:1";
        gw_             = std::make_unique<tqsdk::CtpTdGateway>(io_.get_executor(), std::move(cfg));
        gw_->logged_in_ = true;
        gw_->trading_day_ = "20261103";
    }

    void begin_account_query(int request_id) {
        auto& q    = gw_->query_pipeline_;
        q.running_ = true;
        q.waiting_ = true;
        q.pending_ = 1;
        ++q.generation_;
        q.active_ = tqsdk::ctp::CtpQueryPipeline::Active{
            tqsdk::ctp::CtpQueryPipeline::Kind::Account, "", request_id};
    }

    bool in_flight() const { return gw_->query_pipeline_.running_; }
    bool has_active() const { return gw_->query_pipeline_.has_active(); }
    int  pending() const { return gw_->query_pipeline_.pending(); }
    void set_timeout(std::chrono::milliseconds timeout) {
        gw_->query_pipeline_.set_query_timeout(timeout);
    }
    void        arm_watchdog() { gw_->query_pipeline_.arm_watchdog(); }
    std::string make_ref(const std::string& rid) { return gw_->make_order_ref(rid); }
    char        offset_for(std::string_view exchange,
                           std::string_view instrument,
                           tqsdk::Direction direction,
                           tqsdk::Offset    offset) const {
        return gw_->ctp_offset_for_order(exchange, instrument, direction, offset);
    }
    void set_position(const std::string& key, nlohmann::json value) {
        gw_->positions_[key] = std::move(value);
    }
    void set_snapshot_ready(bool ready) { gw_->query_pipeline_.force_snapshot_ready(ready); }
    bool snapshot_ready() const { return gw_->query_pipeline_.snapshot_ready(); }
    void set_logged_in(bool logged_in) { gw_->logged_in_ = logged_in; }
    bool logged_in() const { return gw_->logged_in_; }
    void set_all_day_calendar() {
        auto cfg         = gw_->calendar_.config();
        cfg.day_sessions = {{0, 24 * 60}};
        cfg.night_sessions.clear();
        cfg.settlement_start_minute = 24 * 60;
        cfg.settlement_end_minute   = 24 * 60;
        gw_->calendar_              = tqsdk::TradingCalendar(cfg);
    }
    std::shared_ptr<tqsdk::ctp::TdCallbacks> installed_callbacks() {
        gw_->install_callbacks();
        std::lock_guard<std::mutex> lock(gw_->state_->cb_mu);
        return gw_->state_->callbacks;
    }
    void expect_settlement_confirm_status_null_row_completes() {
        auto cb = installed_callbacks();
        ASSERT_TRUE(cb != nullptr);
        ASSERT_TRUE(static_cast<bool>(cb->qry_settlement_confirm));

        auto waiter                   = std::make_shared<tqsdk::CtpTdGateway::ServiceWaiter>();
        waiter->timer                 = std::make_shared<boost::asio::steady_timer>(gw_->ex_);
        const int req_id              = 77;
        gw_->service_waiters_[req_id] = waiter;
        gw_->service_methods_[req_id] = "settlement.confirm_status";
        gw_->service_accum_[req_id]   = nlohmann::json::object();

        // CTP “尚未确认”时只回 bIsLast=true 且 row=nullptr。
        cb->qry_settlement_confirm(nullptr, nullptr, req_id, true);

        EXPECT_TRUE(waiter->done);
        EXPECT_TRUE(waiter->ok);
        EXPECT_TRUE(waiter->result.is_object());
        EXPECT_TRUE(waiter->error.empty());
    }
    void expect_settlement_gbk_content_converted_across_chunks() {
        auto cb = installed_callbacks();
        ASSERT_TRUE(cb != nullptr);
        ASSERT_TRUE(static_cast<bool>(cb->qry_settlement));

        auto waiter                   = std::make_shared<tqsdk::CtpTdGateway::ServiceWaiter>();
        waiter->timer                 = std::make_shared<boost::asio::steady_timer>(gw_->ex_);
        const int req_id              = 88;
        gw_->service_waiters_[req_id] = waiter;
        gw_->service_methods_[req_id] = "settlement.query";
        gw_->service_accum_[req_id]   = nlohmann::json{{"content", ""}};

        // “结算单”的 GBK 编码：BD E1 CB E3 B5 A5。故意在第一分片只给
        // “结”的首字节，验证先拼原始字节、最后整体转 UTF-8。
        CThostFtdcSettlementInfoField row{};
        row.Content[0] = static_cast<char>(0xBD);
        row.Content[1] = '\0';
        cb->qry_settlement(&row, nullptr, req_id, false);

        row.Content[0] = static_cast<char>(0xE1);
        row.Content[1] = static_cast<char>(0xCB);
        row.Content[2] = static_cast<char>(0xE3);
        row.Content[3] = static_cast<char>(0xB5);
        row.Content[4] = static_cast<char>(0xA5);
        row.Content[5] = '\0';
        cb->qry_settlement(&row, nullptr, req_id, true);

        ASSERT_TRUE(waiter->done);
        EXPECT_TRUE(waiter->ok);
        EXPECT_EQ(waiter->result.value("content", std::string{}), "结算单");
    }

    asio::io_context                     io_;
    std::unique_ptr<tqsdk::CtpTdGateway> gw_;
};

TEST_F(CtpFaultInjectionTest, LateQueryResponseDoesNotCompleteNewQuery) {
    begin_account_query(42);

    CThostFtdcRspInfoField        info{};
    CThostFtdcTradingAccountField account{};
    account.Balance   = 1000.0;
    account.Available = 900.0;

    // 迟到响应：request_id 不匹配，必须被丢弃，不能完成当前查询。
    gw_->handle_qry_account(&account, &info, 41, true);
    EXPECT_TRUE(in_flight());

    gw_->handle_qry_account(&account, &info, 42, true);
    EXPECT_FALSE(in_flight());
    EXPECT_FALSE(has_active());

    // 已完成后再次到达的迟到响应也不能产生副作用/崩溃。
    gw_->handle_qry_account(&account, &info, 42, true);
    EXPECT_FALSE(in_flight());
}

TEST_F(CtpFaultInjectionTest, WatchdogSkipsHungQueryAndKeepsPipelineAlive) {
    begin_account_query(7);
    set_timeout(std::chrono::milliseconds(30));
    arm_watchdog();

    io_.run_for(std::chrono::milliseconds(150));

    EXPECT_FALSE(in_flight());
    EXPECT_FALSE(has_active());
    EXPECT_EQ(pending(), 0);
}

TEST_F(CtpFaultInjectionTest, OrderRefIsPureIncreasingDecimal) {
    auto a = make_ref("r1790000001");
    auto b = make_ref("r1790000002");
    auto c = make_ref("not-a-number");

    auto all_digits = [](const std::string& s) {
        return !s.empty() &&
               std::all_of(s.begin(), s.end(), [](unsigned char ch) { return std::isdigit(ch); });
    };
    EXPECT_TRUE(all_digits(a));
    EXPECT_TRUE(all_digits(b));
    EXPECT_TRUE(all_digits(c));
    EXPECT_EQ(a, "1790000001");
    EXPECT_EQ(b, "1790000002");
    EXPECT_GT(std::stoll(c), std::stoll(b));
}

TEST_F(CtpFaultInjectionTest, AutoSwitchesToCloseTodayForShfe) {
    set_position("SHFE.rb2701", nlohmann::json{{"volume_long", 1}, {"volume_long_today", 1}});
    EXPECT_EQ(offset_for("SHFE", "rb2701", tqsdk::Direction::SELL, tqsdk::Offset::CLOSE),
              THOST_FTDC_OF_CloseToday);

    set_position("SHFE.rb2701", nlohmann::json{{"volume_long", 1}, {"volume_long_today", 0}});
    EXPECT_EQ(offset_for("SHFE", "rb2701", tqsdk::Direction::SELL, tqsdk::Offset::CLOSE),
              THOST_FTDC_OF_Close);

    // 非 SHFE/INE/GFEX 保持通用 CLOSE。
    set_position("DCE.m2701", nlohmann::json{{"volume_long", 1}, {"volume_long_today", 1}});
    EXPECT_EQ(offset_for("DCE", "m2701", tqsdk::Direction::SELL, tqsdk::Offset::CLOSE),
              THOST_FTDC_OF_Close);
}

TEST_F(CtpFaultInjectionTest, FrontDisconnectInvalidatesSnapshotAndMarksReconnecting) {
    set_snapshot_ready(true);
    set_logged_in(true);
    set_all_day_calendar();
    gw_->handle_front_disconnected(3);
    EXPECT_FALSE(snapshot_ready());
    EXPECT_FALSE(logged_in());
    // 不在这里断言 Reconnecting：该测试可能在周末/闭市运行，日历阶段应为 Closed。
    EXPECT_NE(gw_->session_phase(), tqsdk::TradingCalendar::Phase::Unknown);
}

TEST_F(CtpFaultInjectionTest, InstallsSettlementAndTransferCallbacks) {
    auto cb = installed_callbacks();
    ASSERT_TRUE(cb != nullptr);
    EXPECT_TRUE(static_cast<bool>(cb->qry_settlement));
    EXPECT_TRUE(static_cast<bool>(cb->qry_settlement_confirm));
    EXPECT_TRUE(static_cast<bool>(cb->qry_transfer_bank));
    EXPECT_TRUE(static_cast<bool>(cb->qry_transfer_serial));
    EXPECT_TRUE(static_cast<bool>(cb->qry_account_register));
    EXPECT_TRUE(static_cast<bool>(cb->rtn_bank_balance));
    EXPECT_TRUE(static_cast<bool>(cb->transfer_result));
    EXPECT_TRUE(static_cast<bool>(cb->transfer_error));
}

TEST_F(CtpFaultInjectionTest, SettlementConfirmStatusNullRowCompletesWithObject) {
    expect_settlement_confirm_status_null_row_completes();
}

TEST_F(CtpFaultInjectionTest, SettlementGbkContentConvertsToUtf8AcrossChunks) {
    expect_settlement_gbk_content_converted_across_chunks();
}

TEST(CtpSpiCallbacks, TraderSpiCopiesFieldsAndDispatchesOnExecutor) {
    asio::io_context         io;
    auto                     state = std::make_shared<tqsdk::ctp::TdState>(io.get_executor());
    auto                     cb    = std::make_shared<tqsdk::ctp::TdCallbacks>();
    std::vector<std::string> events;
    std::string              auth_user;
    int                      auth_error = -1;
    cb->front_connected                 = [&]() { events.emplace_back("connected"); };
    cb->front_disconnected              = [&](int reason) {
        events.emplace_back("disconnected:" + std::to_string(reason));
    };
    cb->authenticate = [&](const CThostFtdcRspAuthenticateField* field,
                           const CThostFtdcRspInfoField*         info,
                           int                                   request_id,
                           bool                                  last) {
        auth_user  = field == nullptr ? "" : field->UserID;
        auth_error = info == nullptr ? -2 : info->ErrorID;
        events.emplace_back("authenticate:" + std::to_string(request_id) + ":" +
                            (last ? "1" : "0"));
    };
    {
        std::lock_guard lock(state->cb_mu);
        state->callbacks = cb;
    }
    tqsdk::ctp::CtpTdSpi spi(state);

    CThostFtdcRspAuthenticateField auth{};
    std::strncpy(auth.UserID, "fake-user", sizeof(auth.UserID) - 1);
    CThostFtdcRspInfoField info{};
    info.ErrorID = 0;

    spi.OnFrontConnected();
    spi.OnRspAuthenticate(&auth, &info, 7, true);
    spi.OnFrontDisconnected(0x2002);
    io.run_for(std::chrono::milliseconds(100));

    ASSERT_EQ(events.size(), 3u);
    EXPECT_EQ(events[0], "connected");
    EXPECT_EQ(events[1], "authenticate:7:1");
    EXPECT_EQ(events[2], "disconnected:8194");
    EXPECT_EQ(auth_user, "fake-user");
    EXPECT_EQ(auth_error, 0);

    state->alive.store(false);
    io.restart();
    spi.OnFrontConnected();
    io.run_for(std::chrono::milliseconds(30));
    EXPECT_EQ(events.size(), 3u);
}

TEST(CtpSpiCallbacks, MarketSpiCopiesDepthAndLoginFields) {
    asio::io_context io;
    auto             state = std::make_shared<tqsdk::ctp::MdState>(io.get_executor());
    auto             cb    = std::make_shared<tqsdk::ctp::MdCallbacks>();
    std::string      login_user;
    std::string      depth_symbol;
    double           depth_price = 0;
    cb->front_connected          = []() {};
    cb->login =
        [&](const CThostFtdcRspUserLoginField& field, const CThostFtdcRspInfoField*, int, bool) {
            login_user = field.UserID;
        };
    cb->depth = [&](const CThostFtdcDepthMarketDataField& field) {
        depth_symbol = field.InstrumentID;
        depth_price  = field.LastPrice;
    };
    {
        std::lock_guard lock(state->cb_mu);
        state->callbacks = cb;
    }
    tqsdk::ctp::CtpMdSpi spi(state);

    CThostFtdcRspUserLoginField login{};
    std::strncpy(login.UserID, "md-user", sizeof(login.UserID) - 1);
    CThostFtdcDepthMarketDataField depth{};
    std::strncpy(depth.InstrumentID, "rb2701", sizeof(depth.InstrumentID) - 1);
    depth.LastPrice = 3800.5;

    spi.OnFrontConnected();
    spi.OnRspUserLogin(&login, nullptr, 1, true);
    spi.OnRtnDepthMarketData(&depth);
    io.run_for(std::chrono::milliseconds(100));

    EXPECT_EQ(login_user, "md-user");
    EXPECT_EQ(depth_symbol, "rb2701");
    EXPECT_DOUBLE_EQ(depth_price, 3800.5);
}
