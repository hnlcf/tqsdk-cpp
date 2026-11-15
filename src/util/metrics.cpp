#include "tqsdk/util/metrics.h"

#include <mutex>
#include <unordered_map>

namespace tqsdk {
namespace metrics {

namespace {

std::mutex& mutex() {
    static std::mutex value;
    return value;
}

std::unordered_map<std::string, int64_t>& values() {
    static std::unordered_map<std::string, int64_t> value;
    return value;
}

} // namespace

void inc(std::string_view key, uint64_t delta) {
    if (key.empty()) {
        return;
    }
    std::lock_guard lock(mutex());
    values()[std::string(key)] += static_cast<int64_t>(delta);
}

void set(std::string_view key, int64_t value) {
    if (key.empty()) {
        return;
    }
    std::lock_guard lock(mutex());
    values()[std::string(key)] = value;
}

nlohmann::json snapshot() {
    std::lock_guard lock(mutex());
    nlohmann::json  out = nlohmann::json::object();
    for (const auto& [key, value] : values()) {
        out[key] = value;
    }
    return out;
}

void reset_for_test() {
    std::lock_guard lock(mutex());
    values().clear();
}

} // namespace metrics
} // namespace tqsdk
