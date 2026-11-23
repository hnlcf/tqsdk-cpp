#pragma once

#include "tqsdk/base/domain/tick.h"
#include "tqsdk/base/pch.h"

#include <functional>
#include <mutex>
#include <vector>

namespace tqsdk {

/// node 在线 tick 的 fanout 服务。TqApi 只负责产生 tick，是否落 TickStore、
/// 是否转发 archive 由这里挂载的 sink 决定。
class TickFanout {
public:
    using Sink = std::function<void(const Tick&)>;

    void set(Sink sink) {
        std::lock_guard lock(mutex_);
        sinks_.clear();
        if (sink) {
            sinks_.push_back(std::move(sink));
        }
    }

    void add(Sink sink) {
        std::lock_guard lock(mutex_);
        if (sink) {
            sinks_.push_back(std::move(sink));
        }
    }

    void emit(const Tick& tick) {
        std::vector<Sink> copy;
        {
            std::lock_guard lock(mutex_);
            copy = sinks_;
        }
        for (auto& sink : copy) {
            if (sink) {
                sink(tick);
            }
        }
    }

    nlohmann::json metrics() const {
        std::lock_guard lock(mutex_);
        return nlohmann::json{{"kind", "tick_fanout"}, {"sinks", sinks_.size()}};
    }

private:
    mutable std::mutex mutex_;
    std::vector<Sink>  sinks_;
};

} // namespace tqsdk
