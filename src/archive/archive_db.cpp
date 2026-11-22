#include "tqsdk/archive/archive_db.h"

#include <duckdb.h>

#include <chrono>

namespace tqsdk::archive {

namespace {

int64_t now_ns() {
    return std::chrono::duration_cast<std::chrono::nanoseconds>(
               std::chrono::system_clock::now().time_since_epoch())
        .count();
}

std::string quote_sql_string(std::string value) {
    std::string out;
    out.reserve(value.size() + 2);
    out.push_back('\'');
    for (char c : value) {
        if (c == '\'') {
            out.push_back('\'');
        }
        out.push_back(c);
    }
    out.push_back('\'');
    return out;
}

std::string take_error(duckdb_result& result) {
    const char* error = duckdb_result_error(&result);
    return error == nullptr ? std::string("duckdb query failed") : std::string(error);
}

struct ResultGuard {
    duckdb_result result{};
    ~ResultGuard() { duckdb_destroy_result(&result); }
    ResultGuard()                              = default;
    ResultGuard(const ResultGuard&)            = delete;
    ResultGuard& operator=(const ResultGuard&) = delete;
};

struct StmtGuard {
    duckdb_prepared_statement statement = nullptr;
    ~StmtGuard() {
        if (statement != nullptr) {
            duckdb_destroy_prepare(&statement);
        }
    }
    StmtGuard()                            = default;
    StmtGuard(const StmtGuard&)            = delete;
    StmtGuard& operator=(const StmtGuard&) = delete;
};

bool exec(duckdb_connection con, const std::string& sql, std::string& error) {
    ResultGuard result;
    if (duckdb_query(con, sql.c_str(), &result.result) != DuckDBSuccess) {
        error = take_error(result.result);
        return false;
    }
    return true;
}

bool prepare(duckdb_connection  con,
             const std::string& sql,
             StmtGuard&         statement,
             std::string&       error) {
    if (duckdb_prepare(con, sql.c_str(), &statement.statement) != DuckDBSuccess) {
        const char* prepare_error = duckdb_prepare_error(statement.statement);
        error                     = prepare_error == nullptr ? std::string("duckdb prepare failed")
                                                             : std::string(prepare_error);
        return false;
    }
    return true;
}

bool execute(duckdb_prepared_statement statement, std::string& error) {
    ResultGuard result;
    if (duckdb_execute_prepared(statement, &result.result) != DuckDBSuccess) {
        error = take_error(result.result);
        return false;
    }
    return true;
}

bool bind_int64(duckdb_prepared_statement statement,
                idx_t                     index,
                int64_t                   value,
                std::string&              error) {
    if (duckdb_bind_int64(statement, index, value) != DuckDBSuccess) {
        error = "duckdb bind int64 failed";
        return false;
    }
    return true;
}

bool bind_uint64(duckdb_prepared_statement statement,
                 idx_t                     index,
                 uint64_t                  value,
                 std::string&              error) {
    if (duckdb_bind_uint64(statement, index, value) != DuckDBSuccess) {
        error = "duckdb bind uint64 failed";
        return false;
    }
    return true;
}

bool bind_double(duckdb_prepared_statement statement,
                 idx_t                     index,
                 double                    value,
                 std::string&              error) {
    if (duckdb_bind_double(statement, index, value) != DuckDBSuccess) {
        error = "duckdb bind double failed";
        return false;
    }
    return true;
}

bool bind_text(duckdb_prepared_statement statement,
               idx_t                     index,
               const std::string&        value,
               std::string&              error) {
    if (duckdb_bind_varchar(statement, index, value.c_str()) != DuckDBSuccess) {
        error = "duckdb bind varchar failed";
        return false;
    }
    return true;
}

std::string value_text(duckdb_result& result, idx_t column, idx_t row) {
    char* text = duckdb_value_varchar(&result, column, row);
    if (text == nullptr) {
        return {};
    }
    std::string out(text);
    duckdb_free(text);
    return out;
}

KlineBar read_bar(duckdb_result& result, idx_t row) {
    KlineBar bar;
    bar.datetime = duckdb_value_int64(&result, 0, row);
    bar.open     = duckdb_value_double(&result, 1, row);
    bar.high     = duckdb_value_double(&result, 2, row);
    bar.low      = duckdb_value_double(&result, 3, row);
    bar.close    = duckdb_value_double(&result, 4, row);
    bar.volume   = duckdb_value_uint64(&result, 5, row);
    bar.open_oi  = duckdb_value_uint64(&result, 6, row);
    bar.close_oi = duckdb_value_uint64(&result, 7, row);
    return bar;
}

} // namespace

struct ArchiveDb::Impl {
    duckdb_database   database   = nullptr;
    duckdb_connection connection = nullptr;

    ~Impl() {
        if (connection != nullptr) {
            duckdb_disconnect(&connection);
        }
        if (database != nullptr) {
            duckdb_close(&database);
        }
    }
};

ArchiveDb::ArchiveDb(const std::filesystem::path& path)
    : path_(path) {}

ArchiveDb::~ArchiveDb() = default;

bool ArchiveDb::open(std::string& error) {
    std::lock_guard lock(mutex_);
    try {
        std::filesystem::create_directories(path_.parent_path());
        impl_ = std::make_unique<Impl>();
        if (duckdb_open(path_.string().c_str(), &impl_->database) != DuckDBSuccess) {
            error = "duckdb_open failed for " + path_.string();
            impl_.reset();
            return false;
        }
        if (duckdb_connect(impl_->database, &impl_->connection) != DuckDBSuccess) {
            error = "duckdb_connect failed for " + path_.string();
            impl_.reset();
            return false;
        }
        // 归档是单写者；限制 DuckDB 内部线程，避免与 TSan 检测到的后台
        // executor 线程竞争，也减少后台资源占用。
        return exec(impl_->connection, "PRAGMA threads=1", error);
    } catch (const std::exception& e) {
        error = e.what();
        return false;
    }
}

bool ArchiveDb::initialize(std::string& error) {
    std::lock_guard lock(mutex_);
    if (!impl_) {
        error = "archive database is not open";
        return false;
    }
    const std::string schema = R"SQL(
        CREATE TABLE IF NOT EXISTS kline_bars (
            symbol VARCHAR NOT NULL,
            duration_ns BIGINT NOT NULL,
            datetime_ns BIGINT NOT NULL,
            open DOUBLE NOT NULL,
            high DOUBLE NOT NULL,
            low DOUBLE NOT NULL,
            close DOUBLE NOT NULL,
            volume UBIGINT NOT NULL,
            open_oi UBIGINT NOT NULL,
            close_oi UBIGINT NOT NULL,
            source VARCHAR NOT NULL,
            updated_ns BIGINT NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS kline_bars_unique
            ON kline_bars(symbol, duration_ns, datetime_ns);
        CREATE TABLE IF NOT EXISTS series_state (
            symbol VARCHAR NOT NULL,
            duration_ns BIGINT NOT NULL,
            earliest_ns BIGINT NOT NULL,
            latest_ns BIGINT NOT NULL,
            complete_before_ns BIGINT NOT NULL,
            status VARCHAR NOT NULL,
            last_error VARCHAR NOT NULL,
            last_run_ns BIGINT NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS series_state_unique
            ON series_state(symbol, duration_ns);
        CREATE TABLE IF NOT EXISTS sync_runs (
            run_id VARCHAR NOT NULL,
            started_ns BIGINT NOT NULL,
            finished_ns BIGINT NOT NULL,
            kind VARCHAR NOT NULL,
            status VARCHAR NOT NULL,
            message VARCHAR NOT NULL
        );
        CREATE TABLE IF NOT EXISTS schema_meta (
            key VARCHAR NOT NULL PRIMARY KEY,
            value VARCHAR NOT NULL
        );
        INSERT OR REPLACE INTO schema_meta(key, value) VALUES ('schema_version', '1');
    )SQL";
    return exec(impl_->connection, schema, error);
}

bool ArchiveDb::upsert_bars(const std::string&           symbol,
                            int64_t                      duration_ns,
                            const std::vector<KlineBar>& bars,
                            std::string_view             source,
                            std::string&                 error) {
    std::lock_guard lock(mutex_);
    if (!impl_) {
        error = "archive database is not open";
        return false;
    }
    if (bars.empty()) {
        return true;
    }
    auto& con = impl_->connection;
    if (!exec(con, "BEGIN TRANSACTION", error) ||
        !exec(con,
              "CREATE OR REPLACE TEMP TABLE _kline_import ("
              "symbol VARCHAR, duration_ns BIGINT, datetime_ns BIGINT, "
              "open DOUBLE, high DOUBLE, low DOUBLE, close DOUBLE, "
              "volume UBIGINT, open_oi UBIGINT, close_oi UBIGINT, "
              "source VARCHAR, updated_ns BIGINT)",
              error)) {
        exec(con, "ROLLBACK", error);
        return false;
    }

    StmtGuard insert;
    if (!prepare(con,
                 "INSERT INTO _kline_import VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
                 insert,
                 error)) {
        exec(con, "ROLLBACK", error);
        return false;
    }
    const int64_t     updated = now_ns();
    const std::string source_text(source);
    for (const auto& bar : bars) {
        if (!bind_text(insert.statement, 1, symbol, error) ||
            !bind_int64(insert.statement, 2, duration_ns, error) ||
            !bind_int64(insert.statement, 3, bar.datetime, error) ||
            !bind_double(insert.statement, 4, bar.open, error) ||
            !bind_double(insert.statement, 5, bar.high, error) ||
            !bind_double(insert.statement, 6, bar.low, error) ||
            !bind_double(insert.statement, 7, bar.close, error) ||
            !bind_uint64(insert.statement, 8, bar.volume, error) ||
            !bind_uint64(insert.statement, 9, bar.open_oi, error) ||
            !bind_uint64(insert.statement, 10, bar.close_oi, error) ||
            !bind_text(insert.statement, 11, source_text, error) ||
            !bind_int64(insert.statement, 12, updated, error) ||
            !execute(insert.statement, error)) {
            exec(con, "ROLLBACK", error);
            return false;
        }
    }
    // 不能用 INSERT OR REPLACE：DuckDB 在带多个 UNIQUE INDEX 的表上会报
    // "Failed to delete all rows from index"，并使连接进入 invalidated 状态。
    // 先 UPDATE 命中行，再 INSERT 不存在的键，语义明确且不会触发索引冲突。
    if (!exec(con,
              "UPDATE kline_bars AS target SET "
              "open=incoming.open, high=incoming.high, low=incoming.low, "
              "close=incoming.close, volume=incoming.volume, "
              "open_oi=incoming.open_oi, close_oi=incoming.close_oi, "
              "source=incoming.source, updated_ns=incoming.updated_ns "
              "FROM _kline_import AS incoming "
              "WHERE target.symbol=incoming.symbol "
              "AND target.duration_ns=incoming.duration_ns "
              "AND target.datetime_ns=incoming.datetime_ns",
              error) ||
        !exec(con,
              "INSERT INTO kline_bars "
              "SELECT DISTINCT incoming.* FROM _kline_import AS incoming "
              "WHERE NOT EXISTS (SELECT 1 FROM kline_bars AS target "
              "WHERE target.symbol=incoming.symbol "
              "AND target.duration_ns=incoming.duration_ns "
              "AND target.datetime_ns=incoming.datetime_ns)",
              error) ||
        !exec(con, "DROP TABLE _kline_import", error) || !exec(con, "COMMIT", error)) {
        exec(con, "ROLLBACK", error);
        return false;
    }
    return true;
}

std::expected<ArchiveBarPage, std::string> ArchiveDb::page_before(const std::string& symbol,
                                                                  int64_t            duration_ns,
                                                                  int64_t            before_ns,
                                                                  int                limit) {
    std::lock_guard lock(mutex_);
    if (!impl_) {
        return std::unexpected("archive database is not open");
    }
    if (limit <= 0) {
        return std::unexpected("limit must be positive");
    }
    try {
        StmtGuard   statement;
        std::string error;
        if (!prepare(impl_->connection,
                     "SELECT datetime_ns, open, high, low, close, volume, open_oi, close_oi "
                     "FROM kline_bars WHERE symbol=? AND duration_ns=? AND datetime_ns<? "
                     "ORDER BY datetime_ns DESC LIMIT ?",
                     statement,
                     error) ||
            !bind_text(statement.statement, 1, symbol, error) ||
            !bind_int64(statement.statement, 2, duration_ns, error) ||
            !bind_int64(statement.statement, 3, before_ns, error) ||
            !bind_int64(statement.statement, 4, static_cast<int64_t>(limit + 1), error)) {
            return std::unexpected(error);
        }
        ResultGuard result;
        if (duckdb_execute_prepared(statement.statement, &result.result) != DuckDBSuccess) {
            return std::unexpected(take_error(result.result));
        }
        const auto     rows = duckdb_row_count(&result.result);
        const auto     take = std::min<idx_t>(rows, static_cast<idx_t>(limit));
        ArchiveBarPage page;
        page.has_more = rows > static_cast<idx_t>(limit);
        page.bars.reserve(take);
        for (idx_t i = 0; i < take; ++i) {
            page.bars.push_back(read_bar(result.result, take - 1 - i));
        }
        return page;
    } catch (const std::exception& e) {
        return std::unexpected(e.what());
    }
}

std::expected<std::vector<KlineBar>, std::string> ArchiveDb::page_range(
    const std::string& symbol, int64_t duration_ns, int64_t start_ns, int64_t end_ns, int limit) {
    std::lock_guard lock(mutex_);
    if (!impl_) {
        return std::unexpected("archive database is not open");
    }
    if (limit <= 0) {
        return std::unexpected("limit must be positive");
    }
    try {
        const int64_t end = end_ns > 0 ? end_ns : std::numeric_limits<int64_t>::max();
        StmtGuard     statement;
        std::string   error;
        if (!prepare(impl_->connection,
                     "SELECT datetime_ns, open, high, low, close, volume, open_oi, close_oi "
                     "FROM kline_bars WHERE symbol=? AND duration_ns=? "
                     "AND datetime_ns>=? AND datetime_ns<? ORDER BY datetime_ns ASC LIMIT ?",
                     statement,
                     error) ||
            !bind_text(statement.statement, 1, symbol, error) ||
            !bind_int64(statement.statement, 2, duration_ns, error) ||
            !bind_int64(statement.statement, 3, start_ns, error) ||
            !bind_int64(statement.statement, 4, end, error) ||
            !bind_int64(statement.statement, 5, static_cast<int64_t>(limit), error)) {
            return std::unexpected(error);
        }
        ResultGuard result;
        if (duckdb_execute_prepared(statement.statement, &result.result) != DuckDBSuccess) {
            return std::unexpected(take_error(result.result));
        }
        std::vector<KlineBar> out;
        out.reserve(static_cast<std::size_t>(duckdb_row_count(&result.result)));
        for (idx_t i = 0; i < duckdb_row_count(&result.result); ++i) {
            out.push_back(read_bar(result.result, i));
        }
        return out;
    } catch (const std::exception& e) {
        return std::unexpected(e.what());
    }
}

std::expected<std::vector<KlineBar>, std::string> ArchiveDb::all_bars(const std::string& symbol,
                                                                      int64_t duration_ns) {
    std::lock_guard lock(mutex_);
    if (!impl_) {
        return std::unexpected("archive database is not open");
    }
    try {
        StmtGuard   statement;
        std::string error;
        if (!prepare(impl_->connection,
                     "SELECT datetime_ns, open, high, low, close, volume, open_oi, close_oi "
                     "FROM kline_bars WHERE symbol=? AND duration_ns=? ORDER BY datetime_ns ASC",
                     statement,
                     error) ||
            !bind_text(statement.statement, 1, symbol, error) ||
            !bind_int64(statement.statement, 2, duration_ns, error)) {
            return std::unexpected(error);
        }
        ResultGuard result;
        if (duckdb_execute_prepared(statement.statement, &result.result) != DuckDBSuccess) {
            return std::unexpected(take_error(result.result));
        }
        std::vector<KlineBar> out;
        out.reserve(static_cast<std::size_t>(duckdb_row_count(&result.result)));
        for (idx_t i = 0; i < duckdb_row_count(&result.result); ++i) {
            out.push_back(read_bar(result.result, i));
        }
        return out;
    } catch (const std::exception& e) {
        return std::unexpected(e.what());
    }
}

bool ArchiveDb::upsert_state(const ArchiveSeriesState& state, std::string& error) {
    std::lock_guard lock(mutex_);
    if (!impl_) {
        error = "archive database is not open";
        return false;
    }
    auto& con = impl_->connection;
    try {
        StmtGuard del;
        if (!prepare(
                con, "DELETE FROM series_state WHERE symbol=? AND duration_ns=?", del, error) ||
            !bind_text(del.statement, 1, state.symbol, error) ||
            !bind_int64(del.statement, 2, state.duration_ns, error) ||
            !execute(del.statement, error)) {
            return false;
        }
        StmtGuard ins;
        if (!prepare(con, "INSERT INTO series_state VALUES (?, ?, ?, ?, ?, ?, ?, ?)", ins, error) ||
            !bind_text(ins.statement, 1, state.symbol, error) ||
            !bind_int64(ins.statement, 2, state.duration_ns, error) ||
            !bind_int64(ins.statement, 3, state.earliest_ns, error) ||
            !bind_int64(ins.statement, 4, state.latest_ns, error) ||
            !bind_int64(ins.statement, 5, state.complete_before_ns, error) ||
            !bind_text(ins.statement, 6, state.status, error) ||
            !bind_text(ins.statement, 7, state.last_error, error) ||
            !bind_int64(ins.statement, 8, state.last_run_ns, error)) {
            return false;
        }
        return execute(ins.statement, error);
    } catch (const std::exception& e) {
        error = e.what();
        return false;
    }
}

std::expected<ArchiveSeriesState, std::string> ArchiveDb::series_state(const std::string& symbol,
                                                                       int64_t duration_ns) {
    std::lock_guard lock(mutex_);
    if (!impl_) {
        return std::unexpected("archive database is not open");
    }
    try {
        StmtGuard   statement;
        std::string error;
        if (!prepare(impl_->connection,
                     "SELECT symbol, duration_ns, earliest_ns, latest_ns, complete_before_ns, "
                     "status, last_error, last_run_ns FROM series_state "
                     "WHERE symbol=? AND duration_ns=?",
                     statement,
                     error) ||
            !bind_text(statement.statement, 1, symbol, error) ||
            !bind_int64(statement.statement, 2, duration_ns, error)) {
            return std::unexpected(error);
        }
        ResultGuard result;
        if (duckdb_execute_prepared(statement.statement, &result.result) != DuckDBSuccess) {
            return std::unexpected(take_error(result.result));
        }
        if (duckdb_row_count(&result.result) == 0) {
            return ArchiveSeriesState{symbol, duration_ns, 0, 0, 0, "missing", "", 0};
        }
        ArchiveSeriesState state;
        state.symbol             = value_text(result.result, 0, 0);
        state.duration_ns        = duckdb_value_int64(&result.result, 1, 0);
        state.earliest_ns        = duckdb_value_int64(&result.result, 2, 0);
        state.latest_ns          = duckdb_value_int64(&result.result, 3, 0);
        state.complete_before_ns = duckdb_value_int64(&result.result, 4, 0);
        state.status             = value_text(result.result, 5, 0);
        state.last_error         = value_text(result.result, 6, 0);
        state.last_run_ns        = duckdb_value_int64(&result.result, 7, 0);
        return state;
    } catch (const std::exception& e) {
        return std::unexpected(e.what());
    }
}

nlohmann::json ArchiveDb::status_json() const {
    std::lock_guard lock(mutex_);
    if (!impl_) {
        return nlohmann::json{{"ok", false}, {"error", "archive database is not open"}};
    }
    try {
        auto count = [&](const std::string& sql) -> int64_t {
            ResultGuard result;
            if (duckdb_query(impl_->connection, sql.c_str(), &result.result) != DuckDBSuccess ||
                duckdb_row_count(&result.result) == 0) {
                return 0;
            }
            return duckdb_value_int64(&result.result, 0, 0);
        };
        return nlohmann::json{
            {"ok", true},
            {"path", path_.string()},
            {"kline_rows", count("SELECT count(*) FROM kline_bars")},
            {"kline_series", count("SELECT count(*) FROM series_state")},
            {"schema_version", "1"},
        };
    } catch (const std::exception& e) {
        return nlohmann::json{{"ok", false}, {"error", e.what()}};
    }
}

std::expected<std::vector<Tick>, std::string> ArchiveDb::read_ticks(
    const std::filesystem::path& ticks_dir, const std::string& symbol, int limit) {
    std::lock_guard lock(mutex_);
    if (!impl_) {
        return std::unexpected("archive database is not open");
    }
    if (limit <= 0) {
        return std::unexpected("limit must be positive");
    }
    try {
        const std::string glob = (ticks_dir / "**" / "*.parquet").string();
        StmtGuard         statement;
        std::string       error;
        if (!prepare(impl_->connection,
                     "SELECT datetime, symbol, last_price, highest, lowest, open, close, "
                     "pre_close, pre_settlement, average, turnover, open_interest, volume, "
                     "bid_price1, bid_price2, bid_price3, bid_price4, bid_price5, "
                     "ask_price1, ask_price2, ask_price3, ask_price4, ask_price5, "
                     "bid_volume1, bid_volume2, bid_volume3, bid_volume4, bid_volume5, "
                     "ask_volume1, ask_volume2, ask_volume3, ask_volume4, ask_volume5 "
                     "FROM read_parquet(?) WHERE symbol=? ORDER BY datetime DESC LIMIT ?",
                     statement,
                     error) ||
            !bind_text(statement.statement, 1, glob, error) ||
            !bind_text(statement.statement, 2, symbol, error) ||
            !bind_int64(statement.statement, 3, static_cast<int64_t>(limit), error)) {
            return std::unexpected(error);
        }
        ResultGuard result;
        if (duckdb_execute_prepared(statement.statement, &result.result) != DuckDBSuccess) {
            const auto message = take_error(result.result);
            if (message.find("No files found") != std::string::npos) {
                return std::vector<Tick>{};
            }
            return std::unexpected(message);
        }
        std::vector<Tick> out;
        out.reserve(static_cast<std::size_t>(duckdb_row_count(&result.result)));
        for (idx_t row = 0; row < duckdb_row_count(&result.result); ++row) {
            Tick tick;
            tick.datetime       = value_text(result.result, 0, row);
            tick.instrument_id  = value_text(result.result, 1, row);
            tick.last_price     = duckdb_value_double(&result.result, 2, row);
            tick.highest        = duckdb_value_double(&result.result, 3, row);
            tick.lowest         = duckdb_value_double(&result.result, 4, row);
            tick.open           = duckdb_value_double(&result.result, 5, row);
            tick.close          = duckdb_value_double(&result.result, 6, row);
            tick.pre_close      = duckdb_value_double(&result.result, 7, row);
            tick.pre_settlement = duckdb_value_double(&result.result, 8, row);
            tick.average        = duckdb_value_double(&result.result, 9, row);
            tick.turnover       = duckdb_value_double(&result.result, 10, row);
            tick.open_interest  = duckdb_value_double(&result.result, 11, row);
            tick.volume         = duckdb_value_uint64(&result.result, 12, row);
            for (int i = 0; i < 5; ++i) {
                tick.bid_price[i]  = duckdb_value_double(&result.result, 13 + i, row);
                tick.ask_price[i]  = duckdb_value_double(&result.result, 18 + i, row);
                tick.bid_volume[i] = duckdb_value_uint64(&result.result, 23 + i, row);
                tick.ask_volume[i] = duckdb_value_uint64(&result.result, 28 + i, row);
            }
            out.push_back(std::move(tick));
        }
        return out;
    } catch (const std::exception& e) {
        return std::unexpected(e.what());
    }
}

bool ArchiveDb::write_ticks_parquet(const std::vector<Tick>&     ticks,
                                    const std::filesystem::path& file,
                                    std::string&                 error) {
    std::lock_guard lock(mutex_);
    if (!impl_) {
        error = "archive database is not open";
        return false;
    }
    if (ticks.empty()) {
        return true;
    }
    std::filesystem::create_directories(file.parent_path());
    auto& con = impl_->connection;
    try {
        if (!exec(con,
                  "CREATE OR REPLACE TEMP TABLE _tick_import ("
                  "datetime VARCHAR, symbol VARCHAR, "
                  "last_price DOUBLE, highest DOUBLE, lowest DOUBLE, open DOUBLE, "
                  "close DOUBLE, pre_close DOUBLE, pre_settlement DOUBLE, "
                  "average DOUBLE, turnover DOUBLE, open_interest DOUBLE, "
                  "volume UBIGINT, "
                  "bid_price1 DOUBLE, bid_price2 DOUBLE, bid_price3 DOUBLE, bid_price4 DOUBLE, "
                  "bid_price5 DOUBLE, "
                  "ask_price1 DOUBLE, ask_price2 DOUBLE, ask_price3 DOUBLE, ask_price4 DOUBLE, "
                  "ask_price5 DOUBLE, "
                  "bid_volume1 UBIGINT, bid_volume2 UBIGINT, bid_volume3 UBIGINT, bid_volume4 "
                  "UBIGINT, bid_volume5 UBIGINT, "
                  "ask_volume1 UBIGINT, ask_volume2 UBIGINT, ask_volume3 UBIGINT, ask_volume4 "
                  "UBIGINT, ask_volume5 UBIGINT)",
                  error)) {
            return false;
        }
        StmtGuard insert;
        if (!prepare(con,
                     "INSERT INTO _tick_import VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, "
                     "?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
                     insert,
                     error)) {
            return false;
        }
        for (const auto& t : ticks) {
            if (!bind_text(insert.statement, 1, t.datetime, error) ||
                !bind_text(insert.statement, 2, t.instrument_id, error) ||
                !bind_double(insert.statement, 3, t.last_price, error) ||
                !bind_double(insert.statement, 4, t.highest, error) ||
                !bind_double(insert.statement, 5, t.lowest, error) ||
                !bind_double(insert.statement, 6, t.open, error) ||
                !bind_double(insert.statement, 7, t.close, error) ||
                !bind_double(insert.statement, 8, t.pre_close, error) ||
                !bind_double(insert.statement, 9, t.pre_settlement, error) ||
                !bind_double(insert.statement, 10, t.average, error) ||
                !bind_double(insert.statement, 11, t.turnover, error) ||
                !bind_double(insert.statement, 12, t.open_interest, error) ||
                !bind_uint64(insert.statement, 13, t.volume, error) ||
                !bind_double(insert.statement, 14, t.bid_price[0], error) ||
                !bind_double(insert.statement, 15, t.bid_price[1], error) ||
                !bind_double(insert.statement, 16, t.bid_price[2], error) ||
                !bind_double(insert.statement, 17, t.bid_price[3], error) ||
                !bind_double(insert.statement, 18, t.bid_price[4], error) ||
                !bind_double(insert.statement, 19, t.ask_price[0], error) ||
                !bind_double(insert.statement, 20, t.ask_price[1], error) ||
                !bind_double(insert.statement, 21, t.ask_price[2], error) ||
                !bind_double(insert.statement, 22, t.ask_price[3], error) ||
                !bind_double(insert.statement, 23, t.ask_price[4], error) ||
                !bind_uint64(insert.statement, 24, t.bid_volume[0], error) ||
                !bind_uint64(insert.statement, 25, t.bid_volume[1], error) ||
                !bind_uint64(insert.statement, 26, t.bid_volume[2], error) ||
                !bind_uint64(insert.statement, 27, t.bid_volume[3], error) ||
                !bind_uint64(insert.statement, 28, t.bid_volume[4], error) ||
                !bind_uint64(insert.statement, 29, t.ask_volume[0], error) ||
                !bind_uint64(insert.statement, 30, t.ask_volume[1], error) ||
                !bind_uint64(insert.statement, 31, t.ask_volume[2], error) ||
                !bind_uint64(insert.statement, 32, t.ask_volume[3], error) ||
                !bind_uint64(insert.statement, 33, t.ask_volume[4], error) ||
                !execute(insert.statement, error)) {
                return false;
            }
        }
        const std::string target = quote_sql_string(file.string());
        if (!exec(con,
                  "COPY (SELECT * FROM _tick_import ORDER BY datetime) TO " + target +
                      " (FORMAT PARQUET, COMPRESSION ZSTD)",
                  error)) {
            return false;
        }
        return exec(con, "DROP TABLE _tick_import", error);
    } catch (const std::exception& e) {
        error = e.what();
        return false;
    }
}

} // namespace tqsdk::archive
