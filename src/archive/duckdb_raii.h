#pragma once

#include "tqsdk/base/pch.h"

#include <duckdb.h>

namespace tqsdk::archive::duckdb {

/// RAII owner for a DuckDB query result. The C API requires destroy_result
/// even when the query failed, so this wrapper centralizes that contract.
class Result {
public:
    Result() = default;
    ~Result();

    Result(const Result&)            = delete;
    Result& operator=(const Result&) = delete;
    Result(Result&& other) noexcept;
    Result& operator=(Result&& other) noexcept;

    duckdb_result*       raw() noexcept { return &result_; }
    const duckdb_result* raw() const noexcept { return &result_; }
    void                 mark_owned() noexcept { owns_ = true; }

    bool        has_error() const;
    std::string error() const;
    idx_t       row_count() const;
    idx_t       column_count();

    std::string text(idx_t column, idx_t row);
    int64_t     i64(idx_t column, idx_t row) const;
    uint64_t    u64(idx_t column, idx_t row) const;
    double      f64(idx_t column, idx_t row) const;

private:
    duckdb_result result_{};
    bool          owns_ = false;
};

/// RAII owner for a prepared statement and the common bind/execute operations.
class Statement {
public:
    Statement() = default;
    ~Statement();

    Statement(const Statement&)            = delete;
    Statement& operator=(const Statement&) = delete;
    Statement(Statement&& other) noexcept;
    Statement& operator=(Statement&& other) noexcept;

    duckdb_prepared_statement  raw() const noexcept { return statement_; }
    duckdb_prepared_statement* out() noexcept { return &statement_; }

    bool bind_text(idx_t index, const std::string& value, std::string& error);
    bool bind_i64(idx_t index, int64_t value, std::string& error);
    bool bind_u64(idx_t index, uint64_t value, std::string& error);
    bool bind_f64(idx_t index, double value, std::string& error);
    bool execute(Result& result, std::string& error);

private:
    duckdb_prepared_statement statement_ = nullptr;
};

/// RAII owner for one DuckDB database/connection pair.
class Connection {
public:
    Connection() = default;
    ~Connection();

    Connection(const Connection&)            = delete;
    Connection& operator=(const Connection&) = delete;
    Connection(Connection&& other) noexcept;
    Connection& operator=(Connection&& other) noexcept;

    bool open(const std::filesystem::path& path, std::string& error);
    /// 共享主 Connection 的 duckdb_database，只创建独立 duckdb_connection。
    bool attach(duckdb_database database, std::string& error);
    void close() noexcept;

    bool query(const std::string& sql, Result& result, std::string& error);
    bool query(const std::string& sql, std::string& error);
    bool prepare(const std::string& sql, Statement& statement, std::string& error);

    duckdb_connection raw() const noexcept { return connection_; }
    duckdb_database   raw_database() const noexcept { return database_; }

private:
    duckdb_database   database_      = nullptr;
    duckdb_connection connection_    = nullptr;
    bool              owns_database_ = true;
};

/// RAII owner for DuckDB's bulk appender. Unlike repeated prepared INSERTs,
/// the appender writes directly into the table and avoids the executor path
/// that crashed under long append-only backfills.
class Appender {
public:
    Appender() = default;
    ~Appender();

    Appender(const Appender&)            = delete;
    Appender& operator=(const Appender&) = delete;
    Appender(Appender&& other) noexcept;
    Appender& operator=(Appender&& other) noexcept;

    bool open(Connection& connection, const std::string& table, std::string& error);
    bool close(std::string& error);
    bool flush(std::string& error);

    bool append_text(const std::string& value, std::string& error);
    bool append_i64(int64_t value, std::string& error);
    bool append_u64(uint64_t value, std::string& error);
    bool append_f64(double value, std::string& error);
    bool end_row(std::string& error);

private:
    bool fail(const char* operation, std::string& error) const;

    duckdb_appender appender_ = nullptr;
};

} // namespace tqsdk::archive::duckdb
