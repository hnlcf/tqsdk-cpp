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
      connection_(other.connection_) {
    other.database_   = nullptr;
    other.connection_ = nullptr;
}

Connection& Connection::operator=(Connection&& other) noexcept {
    if (this != &other) {
        close();
        database_         = other.database_;
        connection_       = other.connection_;
        other.database_   = nullptr;
        other.connection_ = nullptr;
    }
    return *this;
}

bool Connection::open(const std::filesystem::path& path, std::string& error) {
    close();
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

void Connection::close() noexcept {
    if (connection_ != nullptr) {
        duckdb_disconnect(&connection_);
    }
    if (database_ != nullptr) {
        duckdb_close(&database_);
    }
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

} // namespace tqsdk::archive::duckdb
