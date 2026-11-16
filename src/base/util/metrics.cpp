#include "tqsdk/base/util/metrics.h"

#include <array>
#include <mutex>
#include <unordered_map>

namespace tqsdk {
namespace metrics {

namespace {

struct Slot {
    std::string_view     name;
    std::atomic<int64_t> value{0};
    std::atomic<bool>    touched{false};
};

// 热点键固定下来，避免每次 inc 都做 unordered_map 查找和全局 mutex。
// 新增低频指标可以直接使用 fallback；需要进入热路径时再登记到这里。
std::array<Slot, 9>& slots() {
    static std::array<Slot, 9> value{{
        {"auth.requests"},
        {"auth.errors"},
        {"auth.catalog_tokens"},
        {"tls.client_handshakes"},
        {"tls.server_handshakes"},
        {"md.connected"},
        {"md.connects"},
        {"md.reconnects"},
        {"md.errors"},
    }};
    return value;
}

std::mutex& fallback_mutex() {
    static std::mutex value;
    return value;
}

std::unordered_map<std::string, int64_t>& fallback_values() {
    static std::unordered_map<std::string, int64_t> value;
    return value;
}

Slot* find_slot(std::string_view key) noexcept {
    for (auto& slot : slots()) {
        if (slot.name == key) {
            return &slot;
        }
    }
    return nullptr;
}

} // namespace

void inc(std::string_view key, uint64_t delta) {
    if (key.empty()) {
        return;
    }
    if (auto* slot = find_slot(key); slot != nullptr) {
        slot->value.fetch_add(static_cast<int64_t>(delta), std::memory_order_relaxed);
        slot->touched.store(true, std::memory_order_relaxed);
        return;
    }
    std::lock_guard lock(fallback_mutex());
    fallback_values()[std::string(key)] += static_cast<int64_t>(delta);
}

void set(std::string_view key, int64_t value) {
    if (key.empty()) {
        return;
    }
    if (auto* slot = find_slot(key); slot != nullptr) {
        slot->value.store(value, std::memory_order_relaxed);
        slot->touched.store(true, std::memory_order_relaxed);
        return;
    }
    std::lock_guard lock(fallback_mutex());
    fallback_values()[std::string(key)] = value;
}

nlohmann::json snapshot() {
    nlohmann::json out = nlohmann::json::object();
    for (const auto& slot : slots()) {
        if (slot.touched.load(std::memory_order_relaxed)) {
            out[std::string(slot.name)] = slot.value.load(std::memory_order_relaxed);
        }
    }
    std::lock_guard lock(fallback_mutex());
    for (const auto& [key, value] : fallback_values()) {
        out[key] = value;
    }
    return out;
}

void reset_for_test() {
    for (auto& slot : slots()) {
        slot.value.store(0, std::memory_order_relaxed);
        slot.touched.store(false, std::memory_order_relaxed);
    }
    std::lock_guard lock(fallback_mutex());
    fallback_values().clear();
}

} // namespace metrics
} // namespace tqsdk
