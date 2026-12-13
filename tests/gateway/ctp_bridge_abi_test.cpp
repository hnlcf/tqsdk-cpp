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
