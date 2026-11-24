#pragma once

#include "tqsdk/archive/archive_config.h"
#include "tqsdk/archive/archive_db.h"
#include "tqsdk/archive/tq_history_client.h"

namespace tqsdk::archive {

/// 一次 latest-window update 的输入。
struct UpdatePeriod {
    std::string id;
    int64_t     duration_ns = 0;
};

struct UpdateOptions {
    int batch_symbols  = 20;
    int retries        = 3;
    int retry_delay_ms = 5000;
};

struct BackfillJob {
    std::string symbol;
    std::string period;
    int64_t     duration_ns = 0;
};

struct BackfillOptions {
    int  limit          = 1000;
    int  max_pages      = 0;
    bool refresh        = false;
    int  retries        = 3;
    int  retry_delay_ms = 5000;
    int  workers        = 1;
};

/// 从 ArchiveConfig 生成 TQ history client 配置（含代理池）。
TqHistoryClient::Options tq_options_from_config(const ArchiveConfig& cfg,
                                                std::size_t          proxy_index = 0);

/// 最新窗口多合约 update。调用方必须保证 client 与 db 生命周期覆盖 awaitable。
asio::awaitable<nlohmann::json>
update_latest_batches(ArchiveDb&                                    db,
                      TqHistoryClient&                              client,
                      const UpdateOptions&                          options,
                      std::vector<std::string>                      symbols,
                      std::vector<UpdatePeriod>                     periods,
                      std::atomic<bool>*                            cancel   = nullptr,
                      std::function<void(std::size_t, std::size_t)> progress = {});

/// 在 daemon 内执行深历史 backfill。当前使用一个历史 worker，避免阻塞
/// daemon io_context；command-line backfill 仍可使用多 worker。
asio::awaitable<nlohmann::json>
run_backfill_jobs(asio::any_io_executor                         ex,
                  ArchiveDb&                                    db,
                  const ArchiveConfig&                          cfg,
                  const BackfillOptions&                        options,
                  std::vector<BackfillJob>                      jobs,
                  std::atomic<bool>&                            stopping,
                  std::function<void(std::size_t, std::size_t)> progress = {});

/// 执行 10m/1M/3M/12M 派生。
nlohmann::json derive_all_series(ArchiveDb&                      db,
                                 const std::vector<std::string>& symbols,
                                 std::atomic<bool>*              cancel = nullptr);

} // namespace tqsdk::archive
