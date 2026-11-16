#pragma once

#include "tqsdk/base/pch.h"

#include <atomic>

namespace tqsdk {
namespace metrics {

/// 进程级轻量指标注册表。键名使用稳定的层级命名，例如
/// `auth.requests` / `tls.client_handshake_failures`。
///
/// 性能约束：
///   - 已知热点键使用固定槽位 + atomic，不进入全局 mutex；
///   - 未知键使用带 mutex 的 fallback map，兼容扩展指标；
///   - `/metrics` 只在抓取时读取快照，不给每个行情/交易事件增加 IPC。
///
/// 这不是度量服务本身；gw 侧通过 `MetricsService` 把快照暴露给 node。
void           inc(std::string_view key, uint64_t delta = 1);
void           set(std::string_view key, int64_t value);
nlohmann::json snapshot();

/// 仅供单元测试使用；生产路径不要调用。
void reset_for_test();

} // namespace metrics
} // namespace tqsdk
