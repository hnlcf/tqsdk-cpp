#include "tqsdk/ctp_bridge.h"

#include <gtest/gtest.h>

#include <atomic>
#include <string>

namespace {
std::atomic<int> callbacks{0};
void on_event(void*, const char* event) {
    if (event != nullptr) {
        ++callbacks;
    }
}
} // namespace

TEST(CtpBridgeAbi, ReportsAbiVersion) {
    EXPECT_EQ(tq_ctp_abi_version(), 1);
}

TEST(CtpBridgeAbi, CreateSetCallbackDestroy) {
    const char* config = R"({
        "broker_id":"9999","user_id":"test","password":"test",
        "auth_code":"0000000000000000","app_id":"test",
        "td_front":"tcp://127.0.0.1:1","md_front":"tcp://127.0.0.1:1",
        "flow_path":"/tmp/tqsdk_ctp_abi_test"
    })";
    TqCtpBridge* bridge = tq_ctp_create(config);
    ASSERT_NE(bridge, nullptr);
    tq_ctp_set_callback(bridge, on_event, nullptr);
    tq_ctp_destroy(bridge);
    ASSERT_EQ(callbacks.load(), 0);
}

TEST(CtpBridgeAbi, InvalidConfigReturnsNull) {
    EXPECT_EQ(tq_ctp_create(nullptr), nullptr);
    EXPECT_EQ(tq_ctp_create("{"), nullptr);
}

TEST(CtpBridgeAbi, CommandsBeforeStartAreRejected) {
    TqCtpBridge* bridge = tq_ctp_create(R"({"broker_id":"9999","user_id":"test"})");
    ASSERT_NE(bridge, nullptr);
    EXPECT_NE(tq_ctp_subscribe_quotes(bridge, R"(["SHFE.rb2701"])"), 0);
    EXPECT_NE(tq_ctp_insert_order(bridge, R"({"rid":"1","order":{}})"), 0);
    EXPECT_NE(tq_ctp_cancel_order(bridge, R"({"order_id":"1"})"), 0);
    EXPECT_NE(tq_ctp_request_snapshot(bridge), 0);
    EXPECT_NE(tq_ctp_request_service(bridge, R"({"rid":"s1","method":"settlement.query"})"), 0);
    tq_ctp_destroy(bridge);
}

#include "order_state.h"

TEST(CtpOrderState, PendingAckIsDeduplicatedAcrossRtnOrderAndRspInsert) {
    tqsdk::ctp::PendingAcks pending;
    pending.begin_order(12, "r2");
    EXPECT_TRUE(pending.take_order_ack("r2"));
    EXPECT_FALSE(pending.take_order_ack("r2"));
    EXPECT_EQ(pending.resolve_insert_rid("", 12), "r2");
    EXPECT_TRUE(pending.order_requests.empty());
    EXPECT_FALSE(pending.take_order_ack("r2"));
}

TEST(CtpOrderState, EmptyOrderRefFallsBackToRequestIdAndLastRid) {
    tqsdk::ctp::PendingAcks pending;
    pending.begin_order(7, "r1");
    EXPECT_EQ(pending.resolve_insert_rid("", 7), "r1");
    EXPECT_TRUE(pending.order_requests.empty());
    EXPECT_TRUE(pending.take_order_ack("r1"));
    EXPECT_FALSE(pending.take_order_ack("r1"));

    pending.begin_order(8, "r2");
    EXPECT_EQ(pending.resolve_insert_rid("", 999), "r2");
    EXPECT_TRUE(pending.take_order_ack("r2"));

    pending.begin_order(9, "r3");
    EXPECT_EQ(pending.resolve_insert_rid("explicit", 9), "explicit");
    EXPECT_TRUE(pending.order_requests.empty());
    EXPECT_TRUE(pending.take_order_ack("r3"));
}

TEST(CtpOrderState, RejectedRequestsClearPendingAcks) {
    tqsdk::ctp::PendingAcks pending;
    pending.begin_order(3, "bad-order");
    pending.reject_order_request(3, "bad-order");
    EXPECT_FALSE(pending.take_order_ack("bad-order"));
    EXPECT_TRUE(pending.order_requests.empty());

    pending.begin_cancel("cancel-1");
    pending.reject_cancel("cancel-1");
    EXPECT_FALSE(pending.take_cancel_ack("cancel-1"));
    EXPECT_FALSE(pending.take_order_ack("cancel-1"));

    pending.begin_cancel("cancel-2");
    EXPECT_TRUE(pending.take_cancel_ack("cancel-2"));
    EXPECT_FALSE(pending.take_cancel_ack("cancel-2"));
}

TEST(CtpOrderState, InsertAckSuccessTreatsCanceledAsRejected) {
    EXPECT_TRUE(tqsdk::ctp::order_insert_ack_success(THOST_FTDC_OST_Unknown));
    EXPECT_TRUE(tqsdk::ctp::order_insert_ack_success(THOST_FTDC_OST_NoTradeQueueing));
    EXPECT_TRUE(tqsdk::ctp::order_insert_ack_success(THOST_FTDC_OST_PartTradedQueueing));
    EXPECT_FALSE(tqsdk::ctp::order_insert_ack_success(THOST_FTDC_OST_Canceled));
}

TEST(CtpOrderState, CancelActionUsesSnapshotLoadedOrderIdentity) {
    std::map<std::string, CThostFtdcInputOrderField> inputs;
    std::map<std::string, CThostFtdcOrderField> orders;
    CThostFtdcOrderField order{};
    tqsdk::ctp::copy_ctp_field(order.ExchangeID, sizeof(order.ExchangeID), "INE");
    tqsdk::ctp::copy_ctp_field(order.InstrumentID, sizeof(order.InstrumentID), "sc2701");
    tqsdk::ctp::copy_ctp_field(order.OrderSysID, sizeof(order.OrderSysID), "sys-42");
    order.FrontID = 17;
    order.SessionID = 29;
    orders["snap-1"] = order;

    const auto action = tqsdk::ctp::build_cancel_action(
        "9999", "investor", "snap-1", 1, 2, inputs, orders);
    EXPECT_STREQ(action.BrokerID, "9999");
    EXPECT_STREQ(action.InvestorID, "investor");
    EXPECT_STREQ(action.UserID, "investor");
    EXPECT_STREQ(action.OrderRef, "snap-1");
    EXPECT_STREQ(action.ExchangeID, "INE");
    EXPECT_STREQ(action.InstrumentID, "sc2701");
    EXPECT_STREQ(action.OrderSysID, "sys-42");
    EXPECT_EQ(action.FrontID, 17);
    EXPECT_EQ(action.SessionID, 29);
    EXPECT_EQ(action.ActionFlag, THOST_FTDC_AF_Delete);
}

TEST(CtpOrderState, CancelActionPrefersOrderAndKeepsDefaultsWhenFieldsMissing) {
    std::map<std::string, CThostFtdcInputOrderField> inputs;
    CThostFtdcInputOrderField input{};
    tqsdk::ctp::copy_ctp_field(input.ExchangeID, sizeof(input.ExchangeID), "SHFE");
    tqsdk::ctp::copy_ctp_field(input.InstrumentID, sizeof(input.InstrumentID), "rb2701");
    inputs["r1"] = input;

    std::map<std::string, CThostFtdcOrderField> empty_orders;
    const auto from_input = tqsdk::ctp::build_cancel_action(
        "9999", "u", "r1", 7, 8, inputs, empty_orders);
    EXPECT_STREQ(from_input.ExchangeID, "SHFE");
    EXPECT_STREQ(from_input.InstrumentID, "rb2701");
    EXPECT_EQ(from_input.FrontID, 7);
    EXPECT_EQ(from_input.SessionID, 8);

    std::map<std::string, CThostFtdcOrderField> orders;
    CThostFtdcOrderField order{};
    order.FrontID = 0;
    order.SessionID = 0;
    orders["r1"] = order;
    const auto from_order = tqsdk::ctp::build_cancel_action(
        "9999", "u", "r1", 7, 8, inputs, orders);
    EXPECT_STREQ(from_order.ExchangeID, "SHFE");
    EXPECT_STREQ(from_order.InstrumentID, "rb2701");
    EXPECT_EQ(from_order.FrontID, 7);
    EXPECT_EQ(from_order.SessionID, 8);
}

TEST(CtpOrderState, ParseFrontIdAndFieldTruncation) {
    EXPECT_EQ(tqsdk::ctp::parse_front_id("0"), 0);
    EXPECT_EQ(tqsdk::ctp::parse_front_id(""), 0);
    EXPECT_EQ(tqsdk::ctp::parse_front_id("garbage"), 0);
    EXPECT_EQ(tqsdk::ctp::parse_front_id("12345"), 12345);

    char buffer[4] = {'x', 'x', 'x', 'x'};
    tqsdk::ctp::copy_ctp_field(buffer, sizeof(buffer), "abcdef");
    EXPECT_STREQ(buffer, "abc");
    tqsdk::ctp::copy_ctp_field(buffer, sizeof(buffer), nullptr);
    EXPECT_STREQ(buffer, "");
}
