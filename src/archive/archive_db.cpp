#include "tqsdk/archive/archive_db.h"

#include <duckdb.h>

#include "duckdb_raii.h"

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

using DbConnection = duckdb::Connection;
using DbResult     = duckdb::Result;
using DbStatement  = duckdb::Statement;

bool exec(DbConnection& con, const std::string& sql, std::string& error) {
    return con.query(sql, error);
}

void rollback(DbConnection& con) noexcept {
    std::string ignored;
    (void)con.query("ROLLBACK", ignored);
}

bool prepare(DbConnection&      con,
             const std::string& sql,
             DbStatement&       statement,
             std::string&       error) {
    return con.prepare(sql, statement, error);
}

bool execute(DbStatement& statement, std::string& error) {
    DbResult result;
    return statement.execute(result, error);
}

bool bind_int64(DbStatement& statement, idx_t index, int64_t value, std::string& error) {
    return statement.bind_i64(index, value, error);
}

bool bind_uint64(DbStatement& statement, idx_t index, uint64_t value, std::string& error) {
    return statement.bind_u64(index, value, error);
}

bool bind_double(DbStatement& statement, idx_t index, double value, std::string& error) {
    return statement.bind_f64(index, value, error);
}

bool bind_text(DbStatement& statement, idx_t index, const std::string& value, std::string& error) {
    return statement.bind_text(index, value, error);
}

std::string value_text(DbResult& result, idx_t column, idx_t row) {
    return result.text(column, row);
}

KlineBar read_bar(DbResult& result, idx_t row) {
    KlineBar bar;
    bar.datetime = result.i64(0, row);
    bar.open     = result.f64(1, row);
    bar.high     = result.f64(2, row);
    bar.low      = result.f64(3, row);
    bar.close    = result.f64(4, row);
    bar.volume   = result.u64(5, row);
    bar.open_oi  = result.u64(6, row);
    bar.close_oi = result.u64(7, row);
    return bar;
}

std::string exchange_from_symbol(const std::string& symbol) {
    const auto dot = symbol.find('.');
    if (dot != std::string::npos && symbol.find('@') == std::string::npos) {
        return symbol.substr(0, dot);
    }
    const auto at = symbol.rfind('@');
    if (at != std::string::npos) {
        const auto exchange_dot = symbol.find('.', at + 1);
        if (exchange_dot != std::string::npos) {
            return symbol.substr(at + 1, exchange_dot - at - 1);
        }
    }
    return {};
}

/// Tick parquet files are partitioned by exchange/year/month, not by symbol.
/// Restricting the glob to the symbol's exchange avoids asking DuckDB to open
/// every exchange partition (tens of thousands of files) for one small query.
/// Older archives may not have the exchange partition; fall back to the full
/// tree so existing data remains readable.
std::string tick_parquet_glob(const std::filesystem::path& ticks_dir, const std::string& symbol) {
    const auto exchange = exchange_from_symbol(symbol);
    if (!exchange.empty()) {
        const auto partition = ticks_dir / ("exchange=" + exchange);
        if (std::filesystem::is_directory(partition)) {
            return (partition / "**" / "*.parquet").string();
        }
    }
    return (ticks_dir / "**" / "*.parquet").string();
}

/// The monthly partition still contains thousands of small parquet shards.
/// Names start with `part-<microseconds>-...`, so the newest batches sort
/// lexicographically. A first query over just the newest shards avoids opening
/// the whole month for ordinary "latest N ticks" requests.
std::vector<std::filesystem::path> recent_tick_files(const std::filesystem::path& ticks_dir,
                                                     const std::string&           symbol,
                                                     std::size_t                  limit) {
    const auto exchange = exchange_from_symbol(symbol);
    if (exchange.empty() || limit == 0) {
        return {};
    }
    const auto partition = ticks_dir / ("exchange=" + exchange);
    if (!std::filesystem::is_directory(partition)) {
        return {};
    }

    std::vector<std::filesystem::path> files;
    for (const auto& entry : std::filesystem::recursive_directory_iterator(partition)) {
        if (entry.is_regular_file() && entry.path().extension() == ".parquet") {
            files.push_back(entry.path());
        }
    }
    std::sort(files.begin(), files.end(), [](const auto& left, const auto& right) {
        return left.filename().string() > right.filename().string();
    });
    if (files.size() > limit) {
        files.resize(limit);
    }
    return files;
}

std::string parquet_list_source(const std::vector<std::filesystem::path>& files) {
    std::string sql = "read_parquet([";
    for (std::size_t i = 0; i < files.size(); ++i) {
        if (i > 0) {
            sql.push_back(',');
        }
        sql += quote_sql_string(files[i].string());
    }
    sql += "])";
    return sql;
}

std::expected<std::vector<Tick>, std::string> query_ticks(DbConnection&      reader,
                                                          const std::string& parquet_source,
                                                          const std::string* glob,
                                                          const std::string& symbol,
                                                          int                limit) {
    DbStatement statement;
    std::string error;
    if (!prepare(reader,
                 "SELECT datetime, symbol, last_price, highest, lowest, open, close, "
                 "pre_close, pre_settlement, average, turnover, open_interest, volume, "
                 "bid_price1, bid_price2, bid_price3, bid_price4, bid_price5, "
                 "ask_price1, ask_price2, ask_price3, ask_price4, ask_price5, "
                 "bid_volume1, bid_volume2, bid_volume3, bid_volume4, bid_volume5, "
                 "ask_volume1, ask_volume2, ask_volume3, ask_volume4, ask_volume5 "
                 "FROM " +
                     parquet_source + " WHERE symbol=? ORDER BY datetime DESC LIMIT ?",
                 statement,
                 error)) {
        return std::unexpected(error);
    }
    idx_t index = 1;
    if (glob != nullptr && !bind_text(statement, index++, *glob, error)) {
        return std::unexpected(error);
    }
    if (!bind_text(statement, index++, symbol, error) ||
        !bind_int64(statement, index, static_cast<int64_t>(limit), error)) {
        return std::unexpected(error);
    }
    DbResult    result;
    std::string execute_error;
    if (!statement.execute(result, execute_error)) {
        if (execute_error.find("No files found") != std::string::npos) {
            return std::vector<Tick>{};
        }
        return std::unexpected(execute_error);
    }
    std::vector<Tick> out;
    out.reserve(static_cast<std::size_t>(result.row_count()));
    for (idx_t row = 0; row < result.row_count(); ++row) {
        Tick tick;
        tick.datetime       = value_text(result, 0, row);
        tick.instrument_id  = value_text(result, 1, row);
        tick.last_price     = result.f64(2, row);
        tick.highest        = result.f64(3, row);
        tick.lowest         = result.f64(4, row);
        tick.open           = result.f64(5, row);
        tick.close          = result.f64(6, row);
        tick.pre_close      = result.f64(7, row);
        tick.pre_settlement = result.f64(8, row);
        tick.average        = result.f64(9, row);
        tick.turnover       = result.f64(10, row);
        tick.open_interest  = result.f64(11, row);
        tick.volume         = result.u64(12, row);
        for (int i = 0; i < 5; ++i) {
            tick.bid_price[i]  = result.f64(13 + i, row);
            tick.ask_price[i]  = result.f64(18 + i, row);
            tick.bid_volume[i] = result.u64(23 + i, row);
            tick.ask_volume[i] = result.u64(28 + i, row);
        }
        out.push_back(std::move(tick));
    }
    return out;
}

} // namespace

struct ArchiveDb::Impl {
    DbConnection connection;
    DbConnection reader;
};

ArchiveDb::ArchiveDb(const std::filesystem::path& path)
    : path_(path) {}

ArchiveDb::~ArchiveDb() = default;

bool ArchiveDb::open(std::string& error) {
    std::lock_guard lock(mutex_);
    try {
        std::filesystem::create_directories(path_.parent_path());
        impl_ = std::make_unique<Impl>();
        if (!impl_->connection.open(path_, error)) {
            impl_.reset();
            return false;
        }
        if (!impl_->reader.attach(impl_->connection.raw_database(), error)) {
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

bool ArchiveDb::apply_runtime_limits(const std::string&           memory_limit,
                                     const std::filesystem::path& temp_directory,
                                     const std::string&           max_temp_directory_size,
                                     std::string&                 error) {
    std::lock_guard lock(mutex_);
    if (!impl_) {
        error = "archive database is not open";
        return false;
    }
    try {
        if (!temp_directory.empty()) {
            std::filesystem::create_directories(temp_directory);
            if (!exec(impl_->connection,
                      "PRAGMA temp_directory=" + quote_sql_string(temp_directory.string()),
                      error)) {
                return false;
            }
        }
        if (!memory_limit.empty() && !exec(impl_->connection,
                                           "PRAGMA memory_limit=" + quote_sql_string(memory_limit),
                                           error)) {
            return false;
        }
        if (!max_temp_directory_size.empty() &&
            !exec(impl_->connection,
                  "PRAGMA max_temp_directory_size=" + quote_sql_string(max_temp_directory_size),
                  error)) {
            return false;
        }
        return true;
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
        DROP INDEX IF EXISTS kline_bars_unique;
        CREATE INDEX IF NOT EXISTS kline_bars_lookup
            ON kline_bars(symbol, duration_ns, datetime_ns);
        CREATE TABLE IF NOT EXISTS series_state (
            symbol VARCHAR NOT NULL,
            duration_ns BIGINT NOT NULL,
            earliest_ns BIGINT NOT NULL,
            latest_ns BIGINT NOT NULL,
            complete_before_ns BIGINT NOT NULL,
            history_complete BOOLEAN NOT NULL DEFAULT FALSE,
            last_probe_ns BIGINT NOT NULL DEFAULT 0,
            status VARCHAR NOT NULL,
            last_error VARCHAR NOT NULL,
            last_run_ns BIGINT NOT NULL
        );
        DROP INDEX IF EXISTS series_state_unique;
        CREATE INDEX IF NOT EXISTS series_state_lookup
            ON series_state(symbol, duration_ns, last_run_ns);
        ALTER TABLE series_state ADD COLUMN IF NOT EXISTS history_complete BOOLEAN DEFAULT FALSE;
        ALTER TABLE series_state ADD COLUMN IF NOT EXISTS last_probe_ns BIGINT DEFAULT 0;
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
        INSERT OR REPLACE INTO schema_meta(key, value) VALUES ('schema_version', '2');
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
    if (!exec(con, "BEGIN TRANSACTION", error)) {
        rollback(con);
        return false;
    }

    // Appender 直接写入目标表，避免每页 CREATE TEMP TABLE + INSERT SELECT
    // 走 DuckDB 的 executor/prepared 路径。长时间 append-only 回填时该路径
    // 曾在 VectorCache 分配处崩溃（core 显示 duckdb_execute_prepared）。
    {
        duckdb::Appender appender;
        if (!appender.open(con, "kline_bars", error)) {
            rollback(con);
            return false;
        }
        const int64_t     updated = now_ns();
        const std::string source_text(source);
        for (const auto& bar : bars) {
            if (!appender.append_text(symbol, error) || !appender.append_i64(duration_ns, error) ||
                !appender.append_i64(bar.datetime, error) ||
                !appender.append_f64(bar.open, error) || !appender.append_f64(bar.high, error) ||
                !appender.append_f64(bar.low, error) || !appender.append_f64(bar.close, error) ||
                !appender.append_u64(bar.volume, error) ||
                !appender.append_u64(bar.open_oi, error) ||
                !appender.append_u64(bar.close_oi, error) ||
                !appender.append_text(source_text, error) || !appender.append_i64(updated, error) ||
                !appender.end_row(error)) {
                rollback(con);
                return false;
            }
        }
        if (!appender.close(error)) {
            rollback(con);
            return false;
        }
    }
    if (!exec(con, "COMMIT", error)) {
        rollback(con);
        return false;
    }
    return true;
}

std::expected<ArchiveBarPage, std::string> ArchiveDb::page_before(const std::string& symbol,
                                                                  int64_t            duration_ns,
                                                                  int64_t            before_ns,
                                                                  int                limit) {
    std::lock_guard lock(read_mutex_);
    if (!impl_) {
        return std::unexpected("archive database is not open");
    }
    if (limit <= 0) {
        return std::unexpected("limit must be positive");
    }
    try {
        DbStatement statement;
        std::string error;
        if (!prepare(impl_->reader,
                     "SELECT datetime_ns, open, high, low, close, volume, open_oi, close_oi "
                     "FROM (SELECT datetime_ns, open, high, low, close, volume, open_oi, "
                     "close_oi, row_number() OVER (PARTITION BY symbol, duration_ns, datetime_ns "
                     "ORDER BY updated_ns DESC, rowid DESC) AS rn FROM kline_bars "
                     "WHERE symbol=? AND duration_ns=? AND datetime_ns<?) "
                     "WHERE rn=1 ORDER BY datetime_ns DESC LIMIT ?",
                     statement,
                     error) ||
            !bind_text(statement, 1, symbol, error) ||
            !bind_int64(statement, 2, duration_ns, error) ||
            !bind_int64(statement, 3, before_ns, error) ||
            !bind_int64(statement, 4, static_cast<int64_t>(limit + 1), error)) {
            return std::unexpected(error);
        }
        DbResult result;
        if (!statement.execute(result, error)) {
            return std::unexpected(error);
        }
        const auto     rows = result.row_count();
        const auto     take = std::min<idx_t>(rows, static_cast<idx_t>(limit));
        ArchiveBarPage page;
        page.has_more = rows > static_cast<idx_t>(limit);
        page.bars.reserve(take);
        for (idx_t i = 0; i < take; ++i) {
            page.bars.push_back(read_bar(result, take - 1 - i));
        }
        return page;
    } catch (const std::exception& e) {
        return std::unexpected(e.what());
    }
}

std::expected<std::vector<KlineBar>, std::string> ArchiveDb::page_range(
    const std::string& symbol, int64_t duration_ns, int64_t start_ns, int64_t end_ns, int limit) {
    std::lock_guard lock(read_mutex_);
    if (!impl_) {
        return std::unexpected("archive database is not open");
    }
    if (limit <= 0) {
        return std::unexpected("limit must be positive");
    }
    try {
        const int64_t end = end_ns > 0 ? end_ns : std::numeric_limits<int64_t>::max();
        DbStatement   statement;
        std::string   error;
        if (!prepare(impl_->reader,
                     "SELECT datetime_ns, open, high, low, close, volume, open_oi, close_oi "
                     "FROM (SELECT datetime_ns, open, high, low, close, volume, open_oi, "
                     "close_oi, row_number() OVER (PARTITION BY symbol, duration_ns, datetime_ns "
                     "ORDER BY updated_ns DESC, rowid DESC) AS rn FROM kline_bars "
                     "WHERE symbol=? AND duration_ns=? AND datetime_ns>=? AND datetime_ns<?) "
                     "WHERE rn=1 ORDER BY datetime_ns ASC LIMIT ?",
                     statement,
                     error) ||
            !bind_text(statement, 1, symbol, error) ||
            !bind_int64(statement, 2, duration_ns, error) ||
            !bind_int64(statement, 3, start_ns, error) || !bind_int64(statement, 4, end, error) ||
            !bind_int64(statement, 5, static_cast<int64_t>(limit), error)) {
            return std::unexpected(error);
        }
        DbResult result;
        if (!statement.execute(result, error)) {
            return std::unexpected(error);
        }
        std::vector<KlineBar> out;
        out.reserve(static_cast<std::size_t>(result.row_count()));
        for (idx_t i = 0; i < result.row_count(); ++i) {
            out.push_back(read_bar(result, i));
        }
        return out;
    } catch (const std::exception& e) {
        return std::unexpected(e.what());
    }
}

std::expected<std::vector<KlineBar>, std::string> ArchiveDb::all_bars(const std::string& symbol,
                                                                      int64_t duration_ns) {
    std::lock_guard lock(read_mutex_);
    if (!impl_) {
        return std::unexpected("archive database is not open");
    }
    try {
        DbStatement statement;
        std::string error;
        if (!prepare(impl_->reader,
                     "SELECT datetime_ns, open, high, low, close, volume, open_oi, close_oi "
                     "FROM (SELECT datetime_ns, open, high, low, close, volume, open_oi, "
                     "close_oi, row_number() OVER (PARTITION BY symbol, duration_ns, datetime_ns "
                     "ORDER BY updated_ns DESC, rowid DESC) AS rn FROM kline_bars "
                     "WHERE symbol=? AND duration_ns=?) WHERE rn=1 ORDER BY datetime_ns ASC",
                     statement,
                     error) ||
            !bind_text(statement, 1, symbol, error) ||
            !bind_int64(statement, 2, duration_ns, error)) {
            return std::unexpected(error);
        }
        DbResult result;
        if (!statement.execute(result, error)) {
            return std::unexpected(error);
        }
        std::vector<KlineBar> out;
        out.reserve(static_cast<std::size_t>(result.row_count()));
        for (idx_t i = 0; i < result.row_count(); ++i) {
            out.push_back(read_bar(result, i));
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
        // series_state 也按 append-only 保存，读取时取 last_run_ns 最新记录。
        DbStatement ins;
        if (!prepare(con,
                     "INSERT INTO series_state(symbol, duration_ns, earliest_ns, latest_ns, "
                     "complete_before_ns, history_complete, last_probe_ns, status, last_error, "
                     "last_run_ns) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
                     ins,
                     error) ||
            !bind_text(ins, 1, state.symbol, error) ||
            !bind_int64(ins, 2, state.duration_ns, error) ||
            !bind_int64(ins, 3, state.earliest_ns, error) ||
            !bind_int64(ins, 4, state.latest_ns, error) ||
            !bind_int64(ins, 5, state.complete_before_ns, error) ||
            !bind_int64(ins, 6, state.history_complete ? 1 : 0, error) ||
            !bind_int64(ins, 7, state.last_probe_ns, error) ||
            !bind_text(ins, 8, state.status, error) ||
            !bind_text(ins, 9, state.last_error, error) ||
            !bind_int64(ins, 10, state.last_run_ns, error)) {
            return false;
        }
        return execute(ins, error);
    } catch (const std::exception& e) {
        error = e.what();
        return false;
    }
}

std::expected<ArchiveSeriesState, std::string> ArchiveDb::series_state(const std::string& symbol,
                                                                       int64_t duration_ns) {
    std::lock_guard lock(read_mutex_);
    if (!impl_) {
        return std::unexpected("archive database is not open");
    }
    try {
        DbStatement statement;
        std::string error;
        if (!prepare(impl_->reader,
                     "SELECT symbol, duration_ns, earliest_ns, latest_ns, complete_before_ns, "
                     "history_complete, last_probe_ns, status, last_error, last_run_ns "
                     "FROM series_state WHERE symbol=? AND duration_ns=? "
                     "ORDER BY last_run_ns DESC, rowid DESC LIMIT 1",
                     statement,
                     error) ||
            !bind_text(statement, 1, symbol, error) ||
            !bind_int64(statement, 2, duration_ns, error)) {
            return std::unexpected(error);
        }
        DbResult result;
        if (!statement.execute(result, error)) {
            return std::unexpected(error);
        }
        if (result.row_count() == 0) {
            ArchiveSeriesState missing;
            missing.symbol      = symbol;
            missing.duration_ns = duration_ns;
            missing.status      = "missing";
            return missing;
        }
        ArchiveSeriesState state;
        state.symbol             = value_text(result, 0, 0);
        state.duration_ns        = result.i64(1, 0);
        state.earliest_ns        = result.i64(2, 0);
        state.latest_ns          = result.i64(3, 0);
        state.complete_before_ns = result.i64(4, 0);
        state.history_complete   = result.i64(5, 0) != 0;
        state.last_probe_ns      = result.i64(6, 0);
        state.status             = value_text(result, 7, 0);
        state.last_error         = value_text(result, 8, 0);
        state.last_run_ns        = result.i64(9, 0);
        return state;
    } catch (const std::exception& e) {
        return std::unexpected(e.what());
    }
}

nlohmann::json ArchiveDb::status_json(bool detailed) const {
    std::lock_guard lock(read_mutex_);
    if (!impl_) {
        return nlohmann::json{{"ok", false}, {"error", "archive database is not open"}};
    }
    try {
        auto count = [&](const std::string& sql) -> int64_t {
            DbResult    result;
            std::string query_error;
            if (!impl_->reader.query(sql, result, query_error) || result.row_count() == 0) {
                return 0;
            }
            return result.i64(0, 0);
        };
        auto setting = [&](const char* name) -> std::string {
            DbResult    result;
            std::string query_error;
            if (!impl_->reader.query(
                    std::string("SELECT current_setting('") + name + "')", result, query_error) ||
                result.row_count() == 0) {
                return {};
            }
            return result.text(0, 0);
        };
        nlohmann::json out{
            {"ok", true},
            {"path", path_.string()},
            {"detailed", detailed},
            {"memory_limit", setting("memory_limit")},
            {"temp_directory", setting("temp_directory")},
            {"max_temp_directory_size", setting("max_temp_directory_size")},
            {"schema_version", "2"},
        };
        if (detailed) {
            out["kline_rows"] =
                count("SELECT count(*) FROM (SELECT DISTINCT symbol, duration_ns, datetime_ns "
                      "FROM kline_bars)");
            out["kline_series"] = count(
                "SELECT count(*) FROM (SELECT DISTINCT symbol, duration_ns FROM series_state)");
        } else {
            // /v1/status 必须快速返回；不在这里扫描 18GB kline_bars。
            out["kline_rows"]   = nullptr;
            out["kline_series"] = nullptr;
        }
        return out;
    } catch (const std::exception& e) {
        return nlohmann::json{{"ok", false}, {"error", e.what()}};
    }
}

std::expected<std::vector<Tick>, std::string> ArchiveDb::read_ticks(
    const std::filesystem::path& ticks_dir, const std::string& symbol, int limit) {
    std::lock_guard lock(read_mutex_);
    if (!impl_) {
        return std::unexpected("archive database is not open");
    }
    if (limit <= 0) {
        return std::unexpected("limit must be positive");
    }
    try {
        constexpr std::size_t recent_file_window = 512;
        const auto            files = recent_tick_files(ticks_dir, symbol, recent_file_window);
        if (!files.empty()) {
            auto recent =
                query_ticks(impl_->reader, parquet_list_source(files), nullptr, symbol, limit);
            if (!recent) {
                return std::unexpected(recent.error());
            }
            if (recent->size() == static_cast<std::size_t>(limit)) {
                return recent;
            }
        }

        const std::string glob = tick_parquet_glob(ticks_dir, symbol);
        return query_ticks(impl_->reader, "read_parquet(?)", &glob, symbol, limit);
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
        // Appender 直接写入临时表。tick flush 每 5 秒重复一次，旧实现使用
        // 33 参数 prepared INSERT，在 DuckDB 内部 VectorCache 分配处会崩溃
        // （和 K 线长回填使用 Appender 的原因相同）。
        {
            duckdb::Appender appender;
            if (!appender.open(con, "_tick_import", error)) {
                return false;
            }
            for (const auto& t : ticks) {
                if (!appender.append_text(t.datetime, error) ||
                    !appender.append_text(t.instrument_id, error) ||
                    !appender.append_f64(t.last_price, error) ||
                    !appender.append_f64(t.highest, error) ||
                    !appender.append_f64(t.lowest, error) || !appender.append_f64(t.open, error) ||
                    !appender.append_f64(t.close, error) ||
                    !appender.append_f64(t.pre_close, error) ||
                    !appender.append_f64(t.pre_settlement, error) ||
                    !appender.append_f64(t.average, error) ||
                    !appender.append_f64(t.turnover, error) ||
                    !appender.append_f64(t.open_interest, error) ||
                    !appender.append_u64(t.volume, error) ||
                    !appender.append_f64(t.bid_price[0], error) ||
                    !appender.append_f64(t.bid_price[1], error) ||
                    !appender.append_f64(t.bid_price[2], error) ||
                    !appender.append_f64(t.bid_price[3], error) ||
                    !appender.append_f64(t.bid_price[4], error) ||
                    !appender.append_f64(t.ask_price[0], error) ||
                    !appender.append_f64(t.ask_price[1], error) ||
                    !appender.append_f64(t.ask_price[2], error) ||
                    !appender.append_f64(t.ask_price[3], error) ||
                    !appender.append_f64(t.ask_price[4], error) ||
                    !appender.append_u64(t.bid_volume[0], error) ||
                    !appender.append_u64(t.bid_volume[1], error) ||
                    !appender.append_u64(t.bid_volume[2], error) ||
                    !appender.append_u64(t.bid_volume[3], error) ||
                    !appender.append_u64(t.bid_volume[4], error) ||
                    !appender.append_u64(t.ask_volume[0], error) ||
                    !appender.append_u64(t.ask_volume[1], error) ||
                    !appender.append_u64(t.ask_volume[2], error) ||
                    !appender.append_u64(t.ask_volume[3], error) ||
                    !appender.append_u64(t.ask_volume[4], error) || !appender.end_row(error)) {
                    return false;
                }
            }
            if (!appender.close(error)) {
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

bool ArchiveDb::merge_tick_parquet(const std::vector<std::filesystem::path>& inputs,
                                   const std::filesystem::path&              output,
                                   std::string&                              error) {
    std::lock_guard lock(mutex_);
    if (!impl_) {
        error = "archive database is not open";
        return false;
    }
    if (inputs.empty()) {
        error = "no input files";
        return false;
    }
    try {
        std::string list = "[";
        for (std::size_t i = 0; i < inputs.size(); ++i) {
            if (i > 0) {
                list += ",";
            }
            list += quote_sql_string(inputs[i].string());
        }
        list += "]";
        std::filesystem::create_directories(output.parent_path());
        const std::string target = quote_sql_string(output.string());
        return exec(impl_->connection,
                    "COPY (SELECT DISTINCT * FROM read_parquet(" + list +
                        ") ORDER BY datetime, symbol) TO " + target +
                        " (FORMAT PARQUET, COMPRESSION ZSTD)",
                    error);
    } catch (const std::exception& e) {
        error = e.what();
        return false;
    }
}

} // namespace tqsdk::archive
