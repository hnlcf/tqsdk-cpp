#pragma once

#include "tqsdk/base/pch.h"

namespace tqsdk::archive {

struct ArchiveConfig {
    std::filesystem::path    db           = "archive/archive.duckdb";
    std::filesystem::path    symbols_file = "symbol.json";
    std::filesystem::path    ticks_dir    = "archive/ticks";
    std::string              bind         = "127.0.0.1";
    int                      port         = 18093;
    std::string              token;
    int                      page_limit          = 1000;
    int                      request_interval_ms = 500;
    std::string              kline_run_at        = "03:30";
    std::string              tq_host             = "free-openmd.shinnytech.com";
    std::string              tq_port             = "443";
    std::string              tq_path             = "/t/md/front/mobile";
    std::string              tq_ca_file;
    std::vector<std::string> tq_fallback_hosts;
    int                      tq_reconnect_after      = 200;
    int                      tq_read_timeout_seconds = 30;
};

std::expected<ArchiveConfig, std::string> load_archive_config(const std::filesystem::path& file);

} // namespace tqsdk::archive
