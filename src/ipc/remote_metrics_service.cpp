#include "tqsdk/ipc/remote_metrics_service.h"

#include "tqsdk/base/util/spawn_logged.h"

namespace tqsdk {
namespace ipc {

RemoteMetricsService::RemoteMetricsService(std::shared_ptr<IpcClient> client,
                                           asio::any_io_executor      ex,
                                           std::chrono::milliseconds  refresh_interval)
    : client_(std::move(client)),
      ex_(std::move(ex)),
      refresh_interval_(refresh_interval),
      timer_(ex_) {}

RemoteMetricsService::~RemoteMetricsService() {
    stop();
}

asio::awaitable<IpcResult<void>> RemoteMetricsService::refresh() {
    if (!client_) {
        co_return std::unexpected(
            IpcFailure{IpcErrorCode::closed, "RemoteMetricsService has no IPC client"});
    }
    ServiceRequest request;
    request.service = "metrics";
    request.method  = "snapshot";
    auto response   = co_await client_->request_service(request, std::chrono::seconds(2));
    if (!response) {
        co_return std::unexpected(response.error());
    }
    if (!response->ok) {
        co_return std::unexpected(IpcFailure{IpcErrorCode::protocol, response->error});
    }
    {
        std::lock_guard lock(mutex_);
        snapshot_ = response->result;
    }
    co_return IpcResult<void>{};
}

void RemoteMetricsService::start() {
    if (started_.exchange(true, std::memory_order_acq_rel) ||
        stopped_.load(std::memory_order_acquire)) {
        return;
    }
    auto self = shared_from_this();
    co_spawn_logged(
        ex_,
        [self]() -> asio::awaitable<void> { co_await self->refresh_loop(); },
        "Node.remote_metrics");
}

void RemoteMetricsService::stop() noexcept {
    stopped_.store(true, std::memory_order_release);
    timer_.cancel();
}

nlohmann::json RemoteMetricsService::snapshot() const {
    std::lock_guard lock(mutex_);
    return snapshot_;
}

asio::awaitable<void> RemoteMetricsService::refresh_loop() {
    while (!stopped_.load(std::memory_order_acquire)) {
        auto result = co_await refresh();
        if (!result) {
            SPDLOG_DEBUG("[RemoteMetrics] refresh failed: {} ({})",
                         result.error().detail,
                         ipc_error_name(result.error().code));
        }
        timer_.expires_after(refresh_interval_);
        boost::system::error_code ec;
        co_await timer_.async_wait(asio::redirect_error(asio::use_awaitable, ec));
        if (stopped_.load(std::memory_order_acquire) || ec == asio::error::operation_aborted) {
            co_return;
        }
    }
}

} // namespace ipc
} // namespace tqsdk
