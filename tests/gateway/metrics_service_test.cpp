#include "tqsdk/gateway/metrics_service.h"

#include "tqsdk/base/util/metrics.h"

#include <gtest/gtest.h>

using namespace tqsdk;

namespace {

TEST(MetricsService, SnapshotIncludesProcessMetrics) {
    tqsdk::metrics::reset_for_test();
    tqsdk::metrics::inc("auth.requests");
    tqsdk::metrics::set("md.connected", 1);

    asio::io_context           io;
    tqsdk::MetricsService      service(nullptr, nullptr);
    tqsdk::ipc::ServiceRequest request;
    request.service = "metrics";
    request.method  = "snapshot";

    auto response = asio::co_spawn(io, service.handle(request), asio::use_future);
    io.run();
    const auto result = response.get();

    EXPECT_TRUE(result.ok);
    ASSERT_TRUE(result.result.contains("process"));
    EXPECT_EQ(result.result["process"]["auth.requests"].get<std::int64_t>(), 1);
    EXPECT_EQ(result.result["process"]["md.connected"].get<std::int64_t>(), 1);
    EXPECT_GT(result.result["process"]["pid"].get<std::int64_t>(), 0);
    EXPECT_GE(result.result["process"]["uptime_ms"].get<std::int64_t>(), 0);
    EXPECT_FALSE(result.result.contains("md"));
    EXPECT_FALSE(result.result.contains("td"));

    tqsdk::metrics::reset_for_test();
}

TEST(MetricsService, RejectsUnknownMethod) {
    asio::io_context           io;
    tqsdk::MetricsService      service(nullptr, nullptr);
    tqsdk::ipc::ServiceRequest request;
    request.service = "metrics";
    request.method  = "unknown";

    auto response = asio::co_spawn(io, service.handle(request), asio::use_future);
    io.run();
    const auto result = response.get();

    EXPECT_FALSE(result.ok);
    EXPECT_NE(result.error.find("unknown metrics method"), std::string::npos);
}

} // namespace
