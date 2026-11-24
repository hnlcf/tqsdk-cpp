#pragma once

#include "tqsdk/base/pch.h"

namespace tqsdk::archive {

/// 一个本地 HTTP CONNECT 代理入口。archive 只通过它建立到 TQ 的 TCP
/// 隧道，不会在这里终止 TLS。
struct ArchiveProxyConfig {
    std::string name;
    std::string type = "http";
    std::string host = "127.0.0.1";
    int         port = 10809;
    std::string username;
    std::string password;
};

struct ArchiveUniverseConfig {
    bool                     all      = true;
    bool                     priority = false;
    std::vector<std::string> symbols;
    std::vector<std::string> skip_periods;
};

struct ArchiveTickConfig {
    bool enabled           = false;
    int  batch_size        = 2000;
    int  flush_interval_ms = 5000;
    int  subscribe_chunk   = 200;
    // 文件轮转：优先按大小；0 表示不按大小，仅按小时分区。
    int64_t rotation_bytes       = 256LL * 1024 * 1024;
    int     writer_flush_ms      = 1000;
    int     compact_retain_hours = 24 * 30;
};

struct ArchiveRuntimeConfig {
    int  update_interval_seconds = 1800;
    bool initial_update          = false;
    int  default_workers         = 1;
    int  max_queued_jobs         = 64;
    int  job_retention_days      = 7;
};

struct ArchiveConfig {
    std::filesystem::path db           = "archive/archive.duckdb";
    std::filesystem::path symbols_file = "symbol.json";
    std::filesystem::path ticks_dir    = "archive/ticks";
    std::string           bind         = "127.0.0.1";
    int                   port         = 18093;
    std::string           token;
    int                   page_limit          = 1000;
    int                   request_interval_ms = 500;
    // DuckDB/进程内存上限；空字符串表示使用 DuckDB 默认值。
    std::string                     memory_limit            = "4GB";
    std::filesystem::path           temp_directory          = "run/archived-tmp";
    std::string                     max_temp_directory_size = "20GB";
    std::string                     kline_run_at            = "03:30";
    std::filesystem::path           control_pid_file        = "run/archived.pid";
    std::filesystem::path           control_socket          = "run/archived.sock";
    std::filesystem::path           jobs_db                 = "run/archived-jobs.sqlite3";
    bool                            ingest_enabled          = true;
    std::string                     ingest_bind             = "127.0.0.1";
    int                             ingest_port             = 18094;
    std::string                     ingest_token;
    std::filesystem::path           tick_socket         = "run/archive-tick.sock";
    bool                            tick_socket_enabled = true;
    ArchiveUniverseConfig           universe;
    ArchiveTickConfig               tick;
    ArchiveRuntimeConfig            daemon;
    std::string                     tq_host = "free-openmd.shinnytech.com";
    std::string                     tq_port = "443";
    std::string                     tq_path = "/t/md/front/mobile";
    std::string                     tq_ca_file;
    std::vector<std::string>        tq_fallback_hosts;
    int                             tq_reconnect_after      = 200;
    int                             tq_read_timeout_seconds = 30;
    bool                            tq_proxy_enabled        = false;
    std::vector<ArchiveProxyConfig> tq_proxies;
};

std::expected<ArchiveConfig, std::string> load_archive_config(const std::filesystem::path& file);

} // namespace tqsdk::archive
