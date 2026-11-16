#pragma once

#include "tqsdk/base/gateway/gateway_error.h"
#include "tqsdk/config/model.h"
#include "tqsdk/ipc/remote_metrics_service.h"
#include "tqsdk/node/api/tqapi.h"
#include "tqsdk/node/auth/remote_auth_service.h"
#include "tqsdk/node/data/kline_store.h"

#include <memory>

namespace tqsdk {

/// 用一组 IPC 端点构造 node 侧 Remote 引擎配置。
EngineConfig make_remote_engine_config(const IpcConfig& ipc, std::string account_id);

/// 远程引擎 + 同一条 IPC 上的附属服务。
struct EngineRuntime {
    std::unique_ptr<TqApi>                     api;
    std::shared_ptr<auth::RemoteAuthService>   auth;
    std::shared_ptr<ipc::RemoteMetricsService> metrics;
};

/// 依据运行时引擎配置构造一个 TqApi。
/// 对进程内网关（tq/sim）同步构造；对远程网关需先建立 IPC 连接并完成握手。
asio::awaitable<gateway::GatewayResult<std::unique_ptr<TqApi>>>
make_tqapi(asio::io_context&           ctx,
           const EngineConfig&         cfg,
           asio::any_io_executor       core_ex     = {},
           std::shared_ptr<KlineStore> kline_store = nullptr) noexcept;

/// 与 make_tqapi 相同，但把建连/握手/配置异常隔离为本层 GatewayError。
asio::awaitable<gateway::GatewayResult<std::unique_ptr<TqApi>>>
try_make_tqapi(asio::io_context&           ctx,
               const EngineConfig&         cfg,
               asio::any_io_executor       core_ex     = {},
               std::shared_ptr<KlineStore> kline_store = nullptr) noexcept;

/// 与 make_tqapi 相同，但额外返回共享 IPC 上的 RemoteAuthService。
asio::awaitable<gateway::GatewayResult<EngineRuntime>>
make_engine_runtime(asio::io_context&           ctx,
                    const EngineConfig&         cfg,
                    asio::any_io_executor       core_ex     = {},
                    std::shared_ptr<KlineStore> kline_store = nullptr) noexcept;

} // namespace tqsdk
