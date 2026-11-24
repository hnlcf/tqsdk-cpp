#pragma once

#include <chrono>
#include <cstdint>

namespace tqsdk {

/// Unix epoch 纳秒时间。仅用于跨模块的时间戳/超时比较，不用于协议身份。
inline int64_t wall_time_ns() noexcept {
    return std::chrono::duration_cast<std::chrono::nanoseconds>(
               std::chrono::system_clock::now().time_since_epoch())
        .count();
}

} // namespace tqsdk
