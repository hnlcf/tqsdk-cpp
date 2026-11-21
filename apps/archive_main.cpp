#include "tqsdk/archive/archive_config.h"
#include "tqsdk/archive/archive_db.h"
#include "tqsdk/archive/archive_http_server.h"
#include "tqsdk/archive/period.h"
#include "tqsdk/archive/symbol_universe.h"

#include <CLI/CLI.hpp>

#include <fstream>

namespace {

using namespace tqsdk;
using namespace tqsdk::archive;
using json = nlohmann::json;

struct Options {
    std::string config;
    std::string db;
    std::string symbols_file;
    std::string symbol;
    std::string period;
    std::string source = "imported";
    std::string file;
    std::string bind;
    int         port = 0;
    std::string token;
    int         limit = 1000;
    int64_t     before_ns = 0;
    bool        list_symbols = false;
};

ArchiveConfig effective_config(const Options& options) {
    ArchiveConfig cfg;
    if (!options.config.empty()) {
        auto loaded = load_archive_config(options.config);
        if (!loaded) {
            throw std::runtime_error(loaded.error());
        }
        cfg = std::move(*loaded);
    }
    if (!options.db.empty()) {
        cfg.db = options.db;
    }
    if (!options.symbols_file.empty()) {
        cfg.symbols_file = options.symbols_file;
    }
    if (!options.bind.empty()) {
        cfg.bind = options.bind;
    }
    if (options.port > 0) {
        cfg.port = options.port;
    }
    if (!options.token.empty()) {
        cfg.token = options.token;
    }
    return cfg;
}

int open_initialized(ArchiveDb& db) {
    std::string error;
    if (!db.open(error)) {
        fmt::print(stderr, "open archive db failed: {}\n", error);
        return 1;
    }
    if (!db.initialize(error)) {
        fmt::print(stderr, "initialize archive db failed: {}\n", error);
        return 1;
    }
    return 0;
}

nlohmann::json period_json() {
    nlohmann::json periods = nlohmann::json::array();
    for (const auto& period : kArchivePeriods) {
        periods.push_back(json{{"id", period.id},
                               {"duration_ns", period.duration_ns},
                               {"native", period.native}});
    }
    return periods;
}

nlohmann::json plan_json(const std::vector<ArchiveContract>& contracts, bool list_symbols) {
    std::map<std::string, std::size_t> kinds;
    for (const auto& contract : contracts) {
        ++kinds[contract.kind];
    }
    std::size_t native_periods = 0;
    std::size_t derived_periods = 0;
    for (const auto& period : kArchivePeriods) {
        (period.native ? native_periods : derived_periods)++;
    }
    nlohmann::json out{
        {"symbols", contracts.size()},
        {"kinds", kinds},
        {"periods", period_json()},
        {"series", contracts.size() * kArchivePeriods.size()},
        {"native_series", contracts.size() * native_periods},
        {"derived_series", contracts.size() * derived_periods},
        {"derived", {{"10m", "5m"}, {"3M", "1M"}, {"12M", "1M"}}},
    };
    if (list_symbols) {
        nlohmann::json items = nlohmann::json::array();
        for (const auto& contract : contracts) {
            items.push_back(json{{"symbol", contract.symbol},
                                 {"kind", contract.kind},
                                 {"exchange", contract.exchange},
                                 {"product", contract.product}});
        }
        out["symbol_list"] = std::move(items);
    }
    return out;
}

int command_init(const Options& options) {
    auto cfg = effective_config(options);
    ArchiveDb db(cfg.db);
    if (open_initialized(db) != 0) {
        return 1;
    }
    fmt::print("{}\n", db.status_json().dump(2));
    return 0;
}

int command_plan(const Options& options) {
    auto cfg      = effective_config(options);
    auto universe = load_symbol_universe(cfg.symbols_file);
    if (!universe) {
        fmt::print(stderr, "{}\n", universe.error());
        return 1;
    }
    fmt::print("{}\n", plan_json(*universe, options.list_symbols).dump(2));
    return 0;
}

int command_import(const Options& options) {
    if (options.symbol.empty() || options.period.empty() || options.file.empty()) {
        fmt::print(stderr, "--symbol, --period and --file are required\n");
        return 1;
    }
    const auto duration = period_duration(options.period);
    if (duration == 0) {
        fmt::print(stderr, "unknown period: {}\n", options.period);
        return 1;
    }
    std::ifstream in(options.file);
    if (!in.is_open()) {
        fmt::print(stderr, "cannot open {}\n", options.file);
        return 1;
    }
    nlohmann::json root;
    try {
        in >> root;
    } catch (const std::exception& e) {
        fmt::print(stderr, "parse bars failed: {}\n", e.what());
        return 1;
    }
    const auto* array = &root;
    if (root.is_object()) {
        if (auto it = root.find("bars"); it != root.end()) {
            array = &*it;
        }
    }
    if (!array->is_array()) {
        fmt::print(stderr, "bars must be a JSON array or {{bars:[...]}}\n");
        return 1;
    }
    std::vector<KlineBar> bars;
    bars.reserve(array->size());
    try {
        for (const auto& item : *array) {
            bars.push_back(item.get<KlineBar>());
        }
    } catch (const std::exception& e) {
        fmt::print(stderr, "parse bar failed: {}\n", e.what());
        return 1;
    }
    std::sort(bars.begin(), bars.end(), [](const KlineBar& a, const KlineBar& b) {
        return a.datetime < b.datetime;
    });

    auto cfg = effective_config(options);
    ArchiveDb db(cfg.db);
    if (open_initialized(db) != 0) {
        return 1;
    }
    std::string error;
    if (!db.upsert_bars(options.symbol, duration, bars, options.source, error)) {
        fmt::print(stderr, "upsert bars failed: {}\n", error);
        return 1;
    }
    ArchiveSeriesState state;
    state.symbol      = options.symbol;
    state.duration_ns = duration;
    state.earliest_ns = bars.front().datetime;
    state.latest_ns   = bars.back().datetime;
    state.status      = "ok";
    state.last_run_ns = std::chrono::duration_cast<std::chrono::nanoseconds>(
                            std::chrono::system_clock::now().time_since_epoch())
                            .count();
    if (!db.upsert_state(state, error)) {
        fmt::print(stderr, "upsert state failed: {}\n", error);
        return 1;
    }
    fmt::print("{}\n",
               json{{"ok", true},
                    {"symbol", options.symbol},
                    {"duration_ns", duration},
                    {"bars", bars.size()},
                    {"source", options.source}}
                   .dump(2));
    return 0;
}

int command_query(const Options& options) {
    if (options.symbol.empty() || options.period.empty()) {
        fmt::print(stderr, "--symbol and --period are required\n");
        return 1;
    }
    const auto duration = period_duration(options.period);
    if (duration == 0) {
        fmt::print(stderr, "unknown period: {}\n", options.period);
        return 1;
    }
    auto cfg = effective_config(options);
    ArchiveDb db(cfg.db);
    if (open_initialized(db) != 0) {
        return 1;
    }
    const int64_t before = options.before_ns > 0 ? options.before_ns
                                                  : std::numeric_limits<int64_t>::max();
    auto page = db.page_before(options.symbol, duration, before, options.limit);
    if (!page) {
        fmt::print(stderr, "query failed: {}\n", page.error());
        return 1;
    }
    nlohmann::json bars = nlohmann::json::array();
    for (const auto& bar : page->bars) {
        bars.push_back(bar);
    }
    nlohmann::json out{
        {"symbol", options.symbol},
        {"period", options.period},
        {"duration_ns", duration},
        {"bars", std::move(bars)},
        {"has_more", page->has_more},
        {"source", "archive"},
    };
    if (!page->bars.empty()) {
        out["next_before"] = page->bars.front().datetime;
    }
    fmt::print("{}\n", out.dump(2));
    return 0;
}

int command_status(const Options& options) {
    auto cfg = effective_config(options);
    ArchiveDb db(cfg.db);
    if (open_initialized(db) != 0) {
        return 1;
    }
    fmt::print("{}\n", db.status_json().dump(2));
    return 0;
}

int command_serve(const Options& options) {
    auto cfg = effective_config(options);
    ArchiveDb db(cfg.db);
    if (open_initialized(db) != 0) {
        return 1;
    }
    ArchiveHttpServer server(db, cfg.bind, cfg.port, cfg.token);
    std::string        error;
    if (!server.listen(error)) {
        fmt::print(stderr, "archive listen failed: {}\n", error);
        return 1;
    }
    fmt::print("archive listening on http://{}:{}\n", cfg.bind, server.port());
    server.run();
    return 0;
}

} // namespace

int main(int argc, char** argv) {
    CLI::App app{"tqsdk-archive: DuckDB K-line archive + Parquet tick archive"};
    Options  options;

    app.add_option("-c,--config", options.config, "Archive TOML config");
    app.add_option("--db", options.db, "Overrides archive.db");
    app.add_option("--symbols-file", options.symbols_file, "Overrides archive.symbols_file");
    app.require_subcommand(1);

    auto* init_cmd = app.add_subcommand("init", "Create archive DuckDB schema");
    auto* plan_cmd = app.add_subcommand("plan", "Print archive symbol/period plan");
    auto* import_cmd = app.add_subcommand("import", "Import bars from a JSON file");
    auto* query_cmd = app.add_subcommand("query", "Query archived bars");
    auto* status_cmd = app.add_subcommand("status", "Show archive status");
    auto* serve_cmd = app.add_subcommand("serve", "Start archive HTTP query service");

    (void)init_cmd;
    plan_cmd->add_flag("--all-symbols", options.list_symbols, "Include full symbol list");
    import_cmd->add_option("--symbol", options.symbol, "Instrument id")->required();
    import_cmd->add_option("--period", options.period, "1m/5m/.../12M")->required();
    import_cmd->add_option("--file", options.file, "JSON array or {bars:[...]}")->required();
    import_cmd->add_option("--source", options.source, "Source label")->default_val("imported");
    query_cmd->add_option("--symbol", options.symbol, "Instrument id")->required();
    query_cmd->add_option("--period", options.period, "1m/5m/.../12M")->required();
    query_cmd->add_option("--before-ns", options.before_ns, "Exclusive cursor");
    query_cmd->add_option("--limit", options.limit, "Page size")->default_val(1000);
    serve_cmd->add_option("--bind", options.bind, "HTTP bind address");
    serve_cmd->add_option("--port", options.port, "HTTP port")->check(CLI::Range(1, 65535));
    serve_cmd->add_option("--token", options.token, "Bearer token");

    CLI11_PARSE(app, argc, argv);

    try {
        if (app.got_subcommand("init")) {
            return command_init(options);
        }
        if (app.got_subcommand("plan")) {
            return command_plan(options);
        }
        if (app.got_subcommand("import")) {
            return command_import(options);
        }
        if (app.got_subcommand("query")) {
            return command_query(options);
        }
        if (app.got_subcommand("status")) {
            return command_status(options);
        }
        if (app.got_subcommand("serve")) {
            return command_serve(options);
        }
    } catch (const std::exception& e) {
        fmt::print(stderr, "{}\n", e.what());
        return 1;
    }

    fmt::print(stderr, "no command selected\n");
    return 2;
}
