#pragma once

#include <atomic>
#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <deque>
#include <optional>
#include <string>

namespace tqsdk::serve {

/// Per-WebSocket-client bounded outbound queue.
///
/// This class is only touched on the client's strand. The counters are atomic
/// because /metrics reads them from the data/core strand.
class WsOutboundQueue {
public:
    struct Stats {
        std::atomic<uint64_t> dropped{0};
        std::atomic<uint64_t> enqueued{0};
        std::atomic<uint64_t> dequeued{0};
        std::atomic<uint64_t> peak_messages{0};
        std::atomic<uint64_t> peak_bytes{0};
        std::atomic<uint64_t> slow_closes{0};
        std::atomic<uint64_t> queued_messages{0};
        std::atomic<uint64_t> queued_bytes{0};
    };

    struct Snapshot {
        uint64_t dropped       = 0;
        uint64_t enqueued      = 0;
        uint64_t dequeued      = 0;
        uint64_t peak_messages = 0;
        uint64_t peak_bytes    = 0;
        uint64_t slow_closes   = 0;
        uint64_t queued_messages = 0;
        uint64_t queued_bytes    = 0;
    };

    enum class Priority : uint8_t {
        Market = 0,  ///< quote/kline diff: droppable
        Trading = 1, ///< account/order/trade/position diff: prefer over market
        Control = 2, ///< welcome/subscribed/ack/error/snapshot: never silently dropped
    };

    enum class PushResult {
        Enqueued,
        CloseSlowConsumer,
    };

    WsOutboundQueue(std::size_t max_messages,
                    std::size_t max_bytes,
                    std::size_t slow_close_after)
        : max_messages_(max_messages == 0 ? 1 : max_messages),
          max_bytes_(max_bytes),
          slow_close_after_(slow_close_after) {}

    /// Enqueue one already-encoded message. If the queue exceeds its limits,
    /// the oldest messages are dropped first. Reaching slow_close_after drops
    /// requests the client to close/reconnect so it can obtain a fresh snapshot.
    PushResult push(std::string msg, Priority priority = Priority::Market) {
        const auto incoming = static_cast<std::size_t>(msg.size());
        if (max_bytes_ != 0 && incoming > max_bytes_) {
            // A single oversized frame cannot be made safe by dropping older
            // data. Control frames are never silently lost; ask the caller to
            // close and let the client reconnect.
            if (priority == Priority::Control) {
                stats_.slow_closes.fetch_add(1, std::memory_order_relaxed);
                return PushResult::CloseSlowConsumer;
            }
            note_drop();
            return close_if_slow();
        }

        while (!queue_.empty() &&
               (queue_.size() >= max_messages_ ||
                (max_bytes_ != 0 && bytes_ + incoming > max_bytes_))) {
            if (!drop_one_low_priority()) {
                // Only control frames remain. Do not silently lose them.
                stats_.slow_closes.fetch_add(1, std::memory_order_relaxed);
                return PushResult::CloseSlowConsumer;
            }
            note_drop();
        }
        if (max_bytes_ != 0 && bytes_ + incoming > max_bytes_) {
            if (priority == Priority::Control) {
                stats_.slow_closes.fetch_add(1, std::memory_order_relaxed);
                return PushResult::CloseSlowConsumer;
            }
            note_drop();
            return close_if_slow();
        }

        bytes_ += incoming;
        queue_.push_back(Entry{std::move(msg), priority});
        stats_.enqueued.fetch_add(1, std::memory_order_relaxed);
        stats_.queued_messages.store(queue_.size(), std::memory_order_relaxed);
        stats_.queued_bytes.store(bytes_, std::memory_order_relaxed);
        update_peaks();
        return close_if_slow();
    }

    std::optional<std::string> pop() {
        if (queue_.empty()) {
            return std::nullopt;
        }
        auto out = std::move(queue_.front().bytes);
        bytes_ -= out.size();
        queue_.pop_front();
        stats_.dequeued.fetch_add(1, std::memory_order_relaxed);
        stats_.queued_messages.store(queue_.size(), std::memory_order_relaxed);
        stats_.queued_bytes.store(bytes_, std::memory_order_relaxed);
        return out;
    }

    void clear() noexcept {
        queue_.clear();
        bytes_ = 0;
        stats_.queued_messages.store(0, std::memory_order_relaxed);
        stats_.queued_bytes.store(0, std::memory_order_relaxed);
    }

    bool        empty() const noexcept { return queue_.empty(); }
    std::size_t size() const noexcept { return queue_.size(); }
    std::size_t bytes() const noexcept { return bytes_; }

    Snapshot snapshot() const noexcept {
        return Snapshot{
            stats_.dropped.load(std::memory_order_relaxed),
            stats_.enqueued.load(std::memory_order_relaxed),
            stats_.dequeued.load(std::memory_order_relaxed),
            stats_.peak_messages.load(std::memory_order_relaxed),
            stats_.peak_bytes.load(std::memory_order_relaxed),
            stats_.slow_closes.load(std::memory_order_relaxed),
            stats_.queued_messages.load(std::memory_order_relaxed),
            stats_.queued_bytes.load(std::memory_order_relaxed),
        };
    }

private:
    PushResult close_if_slow() {
        if (slow_close_after_ == 0) {
            return PushResult::Enqueued;
        }
        const auto dropped = stats_.dropped.load(std::memory_order_relaxed);
        if (dropped < slow_close_after_) {
            return PushResult::Enqueued;
        }
        stats_.slow_closes.fetch_add(1, std::memory_order_relaxed);
        return PushResult::CloseSlowConsumer;
    }

    void note_drop() noexcept {
        stats_.dropped.fetch_add(1, std::memory_order_relaxed);
    }

    void pop_front_locked() noexcept {
        if (queue_.empty()) {
            return;
        }
        bytes_ -= queue_.front().bytes.size();
        queue_.pop_front();
        stats_.dequeued.fetch_add(1, std::memory_order_relaxed);
        stats_.queued_messages.store(queue_.size(), std::memory_order_relaxed);
        stats_.queued_bytes.store(bytes_, std::memory_order_relaxed);
    }

    /// Drop the oldest market frame first, then the oldest trading frame.
    /// Control frames are never selected.
    bool drop_one_low_priority() noexcept {
        auto find = [&](Priority priority) {
            return std::find_if(queue_.begin(), queue_.end(), [priority](const Entry& entry) {
                return entry.priority == priority;
            });
        };
        auto it = find(Priority::Market);
        if (it == queue_.end()) {
            it = find(Priority::Trading);
        }
        if (it == queue_.end()) {
            return false;
        }
        bytes_ -= it->bytes.size();
        queue_.erase(it);
        stats_.queued_messages.store(queue_.size(), std::memory_order_relaxed);
        stats_.queued_bytes.store(bytes_, std::memory_order_relaxed);
        return true;
    }

    void update_peaks() noexcept {
        auto peak = stats_.peak_messages.load(std::memory_order_relaxed);
        while (queue_.size() > peak &&
               !stats_.peak_messages.compare_exchange_weak(
                   peak,
                   queue_.size(),
                   std::memory_order_relaxed,
                   std::memory_order_relaxed)) {
        }
        auto peak_bytes = stats_.peak_bytes.load(std::memory_order_relaxed);
        while (bytes_ > peak_bytes &&
               !stats_.peak_bytes.compare_exchange_weak(
                   peak_bytes,
                   bytes_,
                   std::memory_order_relaxed,
                   std::memory_order_relaxed)) {
        }
    }

    std::size_t               max_messages_;
    std::size_t               max_bytes_;
    std::size_t               slow_close_after_;
    struct Entry {
        std::string bytes;
        Priority    priority = Priority::Market;
    };
    std::deque<Entry>         queue_;
    std::size_t               bytes_ = 0;
    Stats                     stats_;
};

} // namespace tqsdk::serve
