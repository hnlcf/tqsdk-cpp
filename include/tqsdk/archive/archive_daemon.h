#pragma once

#include "tqsdk/archive/archive_config.h"

namespace tqsdk::archive {

/// 运行唯一持有 DuckDB 的 archive daemon。阻塞直到 SIGINT/SIGTERM。
/// 所有运行策略来自 ArchiveConfig；一次性任务由 HTTP /v1/jobs 提交。
int run_archive_daemon(const ArchiveConfig& cfg);

} // namespace tqsdk::archive
