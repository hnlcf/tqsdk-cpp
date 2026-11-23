#pragma once

#include "tqsdk/archive/archive_config.h"

namespace tqsdk::archive {

struct ArchiveDaemonOptions {
    bool                     collect_ticks           = false;
    int                      update_interval_seconds = 1800;
    bool                     skip_initial_update     = false;
    int                      workers                 = 1;
    int                      tick_batch_size         = 2000;
    int                      tick_flush_interval_ms  = 5000;
    int                      tick_max_ticks          = 0;
    int                      tick_subscribe_chunk    = 200;
    std::vector<std::string> symbols;
    bool                     all      = false;
    bool                     priority = false;
    std::vector<std::string> skip_periods;
};

/// 运行唯一持有 DuckDB 的 archive daemon。阻塞直到 SIGINT/SIGTERM，
/// 正常停止时返回 0。
int run_archive_daemon(const ArchiveConfig& cfg, const ArchiveDaemonOptions& options);

} // namespace tqsdk::archive
