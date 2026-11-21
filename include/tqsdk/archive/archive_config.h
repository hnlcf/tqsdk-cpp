#pragma once

#include "tqsdk/base/pch.h"

namespace tqsdk::archive {

struct ArchiveConfig {
    std::filesystem::path db            = "archive/archive.duckdb";
    std::filesystem::path symbols_file  = "symbol.json";
    std::filesystem::path ticks_dir     = "archive/ticks";
    std::string           bind           = "127.0.0.1";
    int                   port           = 18093;
    std::string           token;
    int                   page_limit     = 1000;
    int                   request_interval_ms = 500;
    std::string           kline_run_at   = "03:30";
};

std::expected<ArchiveConfig, std::string>
load_archive_config(const std::filesystem::path& file);

} // namespace tqsdk::archive
