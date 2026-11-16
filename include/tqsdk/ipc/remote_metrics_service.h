#pragma once

#include "tqsdk/base/pch.h"

#include "tqsdk/ipc/ipc_client.h"

namespace tqsdk {
namespace ipc {

/// node 侧的 gw 指标快照代理。
///
/// 指标计数仍然只在 gw 进程内完成；本类只在后台低频拉取
/// `metrics.snapshot`，缓存最近一次结果供同步 `/metrics` handler 读取。
/// 因此不会把行情/交易热路径变成 IPC RPC。
class RemoteMetricsService : public std::enable_shared_from_this<RemoteMetricsService> {
public:
    RemoteMetricsService(std::shared_ptr<IpcClient> client,
                         asio::any_io_executor      ex,
                         std::chrono::milliseconds  refresh_interval = std::chrono::seconds(5));
    ~RemoteMetricsService();

    RemoteMetricsService(const RemoteMetricsService&)            = delete;
    RemoteMetricsService& operator=(const RemoteMetricsService&) = delete;

    /// 主动刷新一次；失败返回错误，不覆盖已有快照。
    asio::awaitable<IpcResult<void>> refresh();

    /// 启动立即刷新 + 周期刷新；须在 shared_ptr 生命周期内调用。
    void start();
    void stop() noexcept;

    nlohmann::json snapshot() const;

private:
    asio::awaitable<void> refresh_loop();

    std::shared_ptr<IpcClient> client_;
    asio::any_io_executor      ex_;
    std::chrono::milliseconds  refresh_interval_;
    asio::steady_timer         timer_;
    mutable std::mutex         mutex_;
    nlohmann::json             snapshot_ = nlohmann::json::object();
    std::atomic<bool>          started_{false};
    std::atomic<bool>          stopped_{false};
};

} // namespace ipc
} // namespace tqsdk
