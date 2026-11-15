#pragma once

#include "tqsdk/pch.h"

namespace tqsdk {
namespace metrics {

/// 进程级轻量指标注册表。键名使用稳定的层级命名，例如
/// `auth.requests` / `tls.client_handshake_failures`。
///
/// 设计取舍：
///   - 不引入 Prometheus 依赖；
///   - 所有操作线程安全，调用方可在 io/worker 线程直接计数；
///   - `/metrics` 以 JSON 返回完整快照，便于 curl、脚本和后续适配器消费。
void           inc(std::string_view key, uint64_t delta = 1);
void           set(std::string_view key, int64_t value);
nlohmann::json snapshot();

/// 仅供单元测试使用；生产路径不要调用。
void reset_for_test();

} // namespace metrics
} // namespace tqsdk
