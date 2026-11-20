#include "tqsdk/base/pch.h"

#include "tqsdk/node/serve/ws_outbound_queue.h"

TEST(WsOutboundQueue, DropsOldestAndTracksBytes) {
    tqsdk::serve::WsOutboundQueue queue(2, 100, 0);
    EXPECT_EQ(queue.push("a"), tqsdk::serve::WsOutboundQueue::PushResult::Enqueued);
    EXPECT_EQ(queue.push("bb"), tqsdk::serve::WsOutboundQueue::PushResult::Enqueued);
    EXPECT_EQ(queue.push("ccc"), tqsdk::serve::WsOutboundQueue::PushResult::Enqueued);

    const auto stats = queue.snapshot();
    EXPECT_EQ(stats.dropped, 1u);
    EXPECT_EQ(stats.queued_messages, 2u);
    EXPECT_EQ(stats.queued_bytes, 5u);
    EXPECT_EQ(stats.peak_messages, 2u);

    auto first = queue.pop();
    ASSERT_TRUE(first.has_value());
    EXPECT_EQ(*first, "bb");
    auto second = queue.pop();
    ASSERT_TRUE(second.has_value());
    EXPECT_EQ(*second, "ccc");
    EXPECT_FALSE(queue.pop().has_value());
    EXPECT_EQ(queue.snapshot().queued_bytes, 0u);
}

TEST(WsOutboundQueue, ByteLimitDropsOldest) {
    tqsdk::serve::WsOutboundQueue queue(10, 5, 0);
    EXPECT_EQ(queue.push("1234"), tqsdk::serve::WsOutboundQueue::PushResult::Enqueued);
    EXPECT_EQ(queue.push("56"), tqsdk::serve::WsOutboundQueue::PushResult::Enqueued);

    const auto stats = queue.snapshot();
    EXPECT_EQ(stats.dropped, 1u);
    EXPECT_EQ(stats.queued_messages, 1u);
    EXPECT_EQ(stats.queued_bytes, 2u);
    auto payload = queue.pop();
    ASSERT_TRUE(payload.has_value());
    EXPECT_EQ(*payload, "56");
}

TEST(WsOutboundQueue, ClosesPersistentlySlowConsumer) {
    tqsdk::serve::WsOutboundQueue queue(1, 100, 2);
    EXPECT_EQ(queue.push("a"), tqsdk::serve::WsOutboundQueue::PushResult::Enqueued);
    EXPECT_EQ(queue.push("b"), tqsdk::serve::WsOutboundQueue::PushResult::Enqueued);
    EXPECT_EQ(queue.push("c"),
              tqsdk::serve::WsOutboundQueue::PushResult::CloseSlowConsumer);
    const auto stats = queue.snapshot();
    EXPECT_EQ(stats.dropped, 2u);
    EXPECT_EQ(stats.slow_closes, 1u);
}

TEST(WsOutboundQueue, OversizedMessageIsDropped) {
    tqsdk::serve::WsOutboundQueue queue(10, 3, 1);
    EXPECT_EQ(queue.push("1234"),
              tqsdk::serve::WsOutboundQueue::PushResult::CloseSlowConsumer);
    const auto stats = queue.snapshot();
    EXPECT_EQ(stats.dropped, 1u);
    EXPECT_EQ(stats.queued_messages, 0u);
    EXPECT_EQ(stats.queued_bytes, 0u);
}
