#pragma once

#include "tqsdk/base/pch.h"

#include <SQLiteCpp/SQLiteCpp.h>

#include <filesystem>
#include <memory>

namespace tqsdk::db {

/// node/archive 共用的 SQLite RAII 入口。
///
/// 业务代码通过 `raw()` 使用 SQLiteCpp 的 Statement/Transaction；数据库生命周期、
/// 目录创建、默认 pragma 和 busy timeout 统一在这里维护。
class Sqlite {
public:
    enum class Mode {
        ReadWriteCreate,
        ReadOnly,
    };

    explicit Sqlite(const std::filesystem::path& path,
                    Mode                         mode       = Mode::ReadWriteCreate,
                    int                          busy_ms    = 5000,
                    bool                         full_mutex = true)
        : path_(path) {
        if (path_ != ":memory:" && mode == Mode::ReadWriteCreate) {
            const auto parent = path_.parent_path();
            if (!parent.empty()) {
                std::filesystem::create_directories(parent);
            }
        }
        int flags = mode == Mode::ReadOnly ? SQLite::OPEN_READONLY
                                           : SQLite::OPEN_READWRITE | SQLite::OPEN_CREATE;
        if (full_mutex) {
            flags |= SQLite::OPEN_FULLMUTEX;
        }
        db_ = std::make_unique<SQLite::Database>(path_.string(), flags);
        db_->setBusyTimeout(busy_ms);
    }

    SQLite::Database&            raw() { return *db_; }
    const SQLite::Database&      raw() const { return *db_; }
    const std::filesystem::path& path() const { return path_; }

    void    exec(std::string_view sql) { db_->exec(std::string(sql)); }
    int64_t last_insert_rowid() { return db_->getLastInsertRowid(); }
    int     changes() { return db_->getChanges(); }

    /// 常用读 pragma 的安全设置；只写连接调用。
    void configure_writer() {
        exec("PRAGMA journal_mode=WAL");
        exec("PRAGMA synchronous=NORMAL");
        exec("PRAGMA busy_timeout=5000");
    }

private:
    std::filesystem::path             path_;
    std::unique_ptr<SQLite::Database> db_;
};

/// 打开数据库并执行建表/索引 schema；调用方只需要负责后续读写。
inline std::unique_ptr<Sqlite> open_with_schema(const std::filesystem::path& path,
                                                std::string_view             schema) {
    auto db = std::make_unique<Sqlite>(path);
    db->exec(schema);
    return db;
}

/// 简单事务守卫；析构默认回滚，commit 后失效。
class SqliteTransaction {
public:
    explicit SqliteTransaction(SQLite::Database& db)
        : tx_(db) {}
    void commit() { tx_.commit(); }

private:
    SQLite::Transaction tx_;
};

} // namespace tqsdk::db
