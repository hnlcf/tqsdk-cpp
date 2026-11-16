#include "tqsdk/base/util/metrics.h"

#include <gtest/gtest.h>

TEST(Metrics, CounterAndGaugeSnapshot) {
    tqsdk::metrics::reset_for_test();
    tqsdk::metrics::inc("auth.requests");
    tqsdk::metrics::inc("auth.requests", 2);
    tqsdk::metrics::set("md.connected", 1);
    const auto snapshot = tqsdk::metrics::snapshot();
    EXPECT_EQ(snapshot["auth.requests"].get<int64_t>(), 3);
    EXPECT_EQ(snapshot["md.connected"].get<int64_t>(), 1);
    tqsdk::metrics::reset_for_test();
    EXPECT_TRUE(tqsdk::metrics::snapshot().empty());
}
