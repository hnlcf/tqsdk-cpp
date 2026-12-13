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
