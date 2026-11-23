#include "duckdb_raii.h"

namespace tqsdk::archive::duckdb {

Result::~Result() {
    if (owns_) {
        duckdb_destroy_result(&result_);
    }
}

Result::Result(Result&& other) noexcept
    : result_(other.result_),
      owns_(other.owns_) {
    other.result_ = duckdb_result{};
    other.owns_   = false;
}

Result& Result::operator=(Result&& other) noexcept {
    if (this != &other) {
        if (owns_) {
            duckdb_destroy_result(&result_);
        }
        result_       = other.result_;
        owns_         = other.owns_;
        other.result_ = duckdb_result{};
        other.owns_   = false;
    }
    return *this;
}

bool Result::has_error() const {
    return duckdb_result_error(const_cast<duckdb_result*>(&result_)) != nullptr;
}

std::string Result::error() const {
    const char* text = duckdb_result_error(const_cast<duckdb_result*>(&result_));
    return text == nullptr ? std::string{} : std::string(text);
}

idx_t Result::row_count() const {
    return duckdb_row_count(const_cast<duckdb_result*>(&result_));
}

idx_t Result::column_count() {
    return duckdb_column_count(&result_);
}

std::string Result::text(idx_t column, idx_t row) {
    char* text = duckdb_value_varchar(&result_, column, row);
    if (text == nullptr) {
        return {};
    }
    std::string out(text);
    duckdb_free(text);
    return out;
}

int64_t Result::i64(idx_t column, idx_t row) const {
    return duckdb_value_int64(const_cast<duckdb_result*>(&result_), column, row);
}

uint64_t Result::u64(idx_t column, idx_t row) const {
    return duckdb_value_uint64(const_cast<duckdb_result*>(&result_), column, row);
}

double Result::f64(idx_t column, idx_t row) const {
    return duckdb_value_double(const_cast<duckdb_result*>(&result_), column, row);
}

Statement::~Statement() {
    if (statement_ != nullptr) {
        duckdb_destroy_prepare(&statement_);
    }
}

Statement::Statement(Statement&& other) noexcept
    : statement_(other.statement_) {
    other.statement_ = nullptr;
}

Statement& Statement::operator=(Statement&& other) noexcept {
    if (this != &other) {
        if (statement_ != nullptr) {
            duckdb_destroy_prepare(&statement_);
        }
        statement_       = other.statement_;
        other.statement_ = nullptr;
    }
    return *this;
}

bool Statement::bind_text(idx_t index, const std::string& value, std::string& error) {
    if (duckdb_bind_varchar(statement_, index, value.c_str()) != DuckDBSuccess) {
        error = "duckdb bind varchar failed";
        return false;
    }
    return true;
}

bool Statement::bind_i64(idx_t index, int64_t value, std::string& error) {
    if (duckdb_bind_int64(statement_, index, value) != DuckDBSuccess) {
        error = "duckdb bind int64 failed";
        return false;
    }
    return true;
}

bool Statement::bind_u64(idx_t index, uint64_t value, std::string& error) {
    if (duckdb_bind_uint64(statement_, index, value) != DuckDBSuccess) {
        error = "duckdb bind uint64 failed";
        return false;
    }
    return true;
}

bool Statement::bind_f64(idx_t index, double value, std::string& error) {
    if (duckdb_bind_double(statement_, index, value) != DuckDBSuccess) {
        error = "duckdb bind double failed";
        return false;
    }
    return true;
}

bool Statement::execute(Result& result, std::string& error) {
    const auto state = duckdb_execute_prepared(statement_, result.raw());
    result.mark_owned();
    if (state != DuckDBSuccess) {
        error = result.error();
        return false;
    }
    return true;
}

Connection::~Connection() {
    close();
}

Connection::Connection(Connection&& other) noexcept
    : database_(other.database_),
      connection_(other.connection_),
      owns_database_(other.owns_database_) {
    other.database_      = nullptr;
    other.connection_    = nullptr;
    other.owns_database_ = false;
}

Connection& Connection::operator=(Connection&& other) noexcept {
    if (this != &other) {
        close();
        database_            = other.database_;
        connection_          = other.connection_;
        owns_database_       = other.owns_database_;
        other.database_      = nullptr;
        other.connection_    = nullptr;
        other.owns_database_ = false;
    }
    return *this;
}

bool Connection::open(const std::filesystem::path& path, std::string& error) {
    close();
    owns_database_ = true;
    if (duckdb_open(path.string().c_str(), &database_) != DuckDBSuccess) {
        error = "duckdb_open failed for " + path.string();
        return false;
    }
    if (duckdb_connect(database_, &connection_) != DuckDBSuccess) {
        error = "duckdb_connect failed for " + path.string();
        close();
        return false;
    }
    return true;
}

bool Connection::attach(duckdb_database database, std::string& error) {
    close();
    if (database == nullptr) {
        error = "duckdb attach requires an open database";
        return false;
    }
    database_      = database;
    owns_database_ = false;
    if (duckdb_connect(database_, &connection_) != DuckDBSuccess) {
        error     = "duckdb_connect failed for shared database";
        database_ = nullptr;
        return false;
    }
    return true;
}

void Connection::close() noexcept {
    if (connection_ != nullptr) {
        duckdb_disconnect(&connection_);
    }
    if (owns_database_ && database_ != nullptr) {
        duckdb_close(&database_);
    }
    database_      = nullptr;
    connection_    = nullptr;
    owns_database_ = true;
}

bool Connection::query(const std::string& sql, Result& result, std::string& error) {
    const auto state = duckdb_query(connection_, sql.c_str(), result.raw());
    result.mark_owned();
    if (state != DuckDBSuccess) {
        error = result.error().empty() ? "duckdb query failed" : result.error();
        return false;
    }
    return true;
}

bool Connection::query(const std::string& sql, std::string& error) {
    Result result;
    return query(sql, result, error);
}

bool Connection::prepare(const std::string& sql, Statement& statement, std::string& error) {
    if (duckdb_prepare(connection_, sql.c_str(), statement.out()) != DuckDBSuccess) {
        const char* prepare_error = duckdb_prepare_error(statement.raw());
        error                     = prepare_error == nullptr ? std::string("duckdb prepare failed")
                                                             : std::string(prepare_error);
        return false;
    }
    return true;
}

Appender::~Appender() {
    if (appender_ != nullptr) {
        duckdb_appender_destroy(&appender_);
    }
}

Appender::Appender(Appender&& other) noexcept
    : appender_(other.appender_) {
    other.appender_ = nullptr;
}

Appender& Appender::operator=(Appender&& other) noexcept {
    if (this != &other) {
        if (appender_ != nullptr) {
            duckdb_appender_destroy(&appender_);
        }
        appender_       = other.appender_;
        other.appender_ = nullptr;
    }
    return *this;
}

bool Appender::fail(const char* operation, std::string& error) const {
    const char* detail = appender_ == nullptr ? nullptr : duckdb_appender_error(appender_);
    error = detail == nullptr ? std::string(operation) : fmt::format("{}: {}", operation, detail);
    return false;
}

bool Appender::open(Connection& connection, const std::string& table, std::string& error) {
    if (appender_ != nullptr) {
        duckdb_appender_destroy(&appender_);
    }
    if (duckdb_appender_create(connection.raw(), nullptr, table.c_str(), &appender_) !=
        DuckDBSuccess) {
        return fail("duckdb_appender_create failed", error);
    }
    return true;
}

bool Appender::flush(std::string& error) {
    if (appender_ == nullptr) {
        error = "appender is not open";
        return false;
    }
    if (duckdb_appender_flush(appender_) != DuckDBSuccess) {
        return fail("duckdb_appender_flush failed", error);
    }
    return true;
}

bool Appender::close(std::string& error) {
    if (appender_ == nullptr) {
        return true;
    }
    if (!flush(error)) {
        return false;
    }
    if (duckdb_appender_close(appender_) != DuckDBSuccess) {
        return fail("duckdb_appender_close failed", error);
    }
    return true;
}

bool Appender::append_text(const std::string& value, std::string& error) {
    if (appender_ == nullptr) {
        error = "appender is not open";
        return false;
    }
    if (duckdb_append_varchar_length(appender_, value.data(), static_cast<idx_t>(value.size())) !=
        DuckDBSuccess) {
        return fail("duckdb_append_varchar failed", error);
    }
    return true;
}

bool Appender::append_i64(int64_t value, std::string& error) {
    if (appender_ == nullptr) {
        error = "appender is not open";
        return false;
    }
    if (duckdb_append_int64(appender_, value) != DuckDBSuccess) {
        return fail("duckdb_append_int64 failed", error);
    }
    return true;
}

bool Appender::append_u64(uint64_t value, std::string& error) {
    if (appender_ == nullptr) {
        error = "appender is not open";
        return false;
    }
    if (duckdb_append_uint64(appender_, value) != DuckDBSuccess) {
        return fail("duckdb_append_uint64 failed", error);
    }
    return true;
}

bool Appender::append_f64(double value, std::string& error) {
    if (appender_ == nullptr) {
        error = "appender is not open";
        return false;
    }
    if (duckdb_append_double(appender_, value) != DuckDBSuccess) {
        return fail("duckdb_append_double failed", error);
    }
    return true;
}

bool Appender::end_row(std::string& error) {
    if (appender_ == nullptr) {
        error = "appender is not open";
        return false;
    }
    if (duckdb_appender_end_row(appender_) != DuckDBSuccess) {
        return fail("duckdb_appender_end_row failed", error);
    }
    return true;
}

} // namespace tqsdk::archive::duckdb
