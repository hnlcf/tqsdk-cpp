#pragma once

#include "tqsdk/base/db/sqlite.h"

#include <spdlog/spdlog.h>
#include <sqlite3.h>
#include <SQLiteCpp/Backup.h>

#include <chrono>
#include <filesystem>
#include <stdexcept>
#include <string>
#include <thread>

namespace tqsdk::archive::detail {

/// 把旧版 `archive/jobs.sqlite3` 一次性复制到新的 run/ 路径。
///
/// 只读打开 legacy，目标只在不存在时创建；旧文件保留，不删除、不 checkpoint，
/// 避免 daemon 的 journal 迁移修改 archive 数据目录里的原始文件。
inline bool migrate_legacy_job_journal(const std::filesystem::path& legacy,
                                       const std::filesystem::path& target,
                                       std::string*                 error = nullptr) {
    if (legacy.empty() || target.empty() || legacy == target) {
        return true;
    }
    std::error_code ec;
    if (!std::filesystem::exists(legacy, ec) || std::filesystem::exists(target, ec)) {
        return true;
    }
    try {
        const auto parent = target.parent_path();
        if (!parent.empty()) {
            std::filesystem::create_directories(parent, ec);
        }
        db::Sqlite     source(legacy, db::Sqlite::Mode::ReadOnly, 5000, false);
        db::Sqlite     destination(target);
        SQLite::Backup backup(destination.raw(), source.raw());
        int            rc = SQLITE_OK;
        for (int attempt = 0; attempt < 50; ++attempt) {
            rc = backup.executeStep();
            if (rc != SQLITE_BUSY && rc != SQLITE_LOCKED) {
                break;
            }
            std::this_thread::sleep_for(std::chrono::milliseconds(100));
        }
        if (rc != SQLITE_DONE) {
            throw std::runtime_error("SQLite backup did not complete");
        }
        SPDLOG_INFO(
            "[archive] migrated legacy job journal {} -> {}", legacy.string(), target.string());
        return true;
    } catch (const std::exception& e) {
        std::error_code cleanup_ec;
        std::filesystem::remove(target, cleanup_ec);
        if (error != nullptr) {
            *error = e.what();
        }
        return false;
    }
}

} // namespace tqsdk::archive::detail
