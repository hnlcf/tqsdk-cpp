#include "tqsdk/adapters/tq/tq_md_gateway.h"
#include "tqsdk/archive/archive_config.h"
#include "tqsdk/archive/archive_db.h"
#include "tqsdk/archive/archive_http_server.h"
#include "tqsdk/archive/period.h"
#include "tqsdk/archive/symbol_universe.h"
#include "tqsdk/archive/tq_history_client.h"
#include "tqsdk/base/domain/tick.h"

#include <boost/asio/co_spawn.hpp>
#include <boost/asio/io_context.hpp>
#include <boost/asio/use_future.hpp>

#include <CLI/CLI.hpp>

#include <fstream>
#include <thread>

namespace {

using namespace tqsdk;
using namespace tqsdk::archive;
namespace asio = boost::asio;
using json     = nlohmann::json;

struct Options {
    std::string              config;
    std::string              db;
    std::string              symbols_file;
    std::string              symbol;
    std::string              period;
    std::string              source = "imported";
    std::string              file;
    std::string              bind;
    int                      port = 0;
    std::string              token;
    int                      limit          = 1000;
    int64_t                  before_ns      = 0;
    bool                     list_symbols   = false;
    bool                     all            = false;
    bool                     refresh        = false;
    bool                     serve_collect  = false;
    bool                     priority       = false;
    int                      max_pages      = 0;
    int                      max_symbols    = 0;
    int                      retries        = 3;
    int                      retry_delay_ms = 5000;
    int                      workers        = 1;
    std::vector<std::string> collect_symbols;
    std::vector<std::string> skip_periods;
    int                      batch_size              = 2000;
    int                      flush_interval_ms       = 5000;
    int                      max_ticks               = 0;
    int                      subscribe_chunk         = 200;
    int                      batch_symbols           = 20;
    int                      update_interval_seconds = 1800;
    bool                     skip_initial_update     = false;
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

TqHistoryClient::Options make_tq_options(const ArchiveConfig& cfg, std::size_t proxy_index = 0) {
    TqHistoryClient::Options options;
    options.host                 = cfg.tq_host;
    options.port                 = cfg.tq_port;
    options.path                 = cfg.tq_path;
    options.ca_file              = cfg.tq_ca_file;
    options.fallback_hosts       = cfg.tq_fallback_hosts;
    options.request_interval_ms  = cfg.request_interval_ms;
    options.reconnect_after      = cfg.tq_reconnect_after;
    options.read_timeout_seconds = cfg.tq_read_timeout_seconds;
    if (cfg.tq_proxy_enabled) {
        for (const auto& proxy : cfg.tq_proxies) {
            options.proxies.push_back(TqHistoryClient::Proxy{proxy.name,
                                                             proxy.type,
                                                             proxy.host,
                                                             static_cast<uint16_t>(proxy.port),
                                                             proxy.username,
                                                             proxy.password});
        }
        if (!options.proxies.empty()) {
            options.proxy_index = proxy_index % options.proxies.size();
        }
    }
    return options;
}

bool period_is_skipped(const Options& options, std::string_view id) {
    return std::any_of(options.skip_periods.begin(),
                       options.skip_periods.end(),
                       [&](const auto& skip) { return skip == id; });
}

int validate_skip_periods(const Options& options) {
    for (const auto& id : options.skip_periods) {
        if (find_period(id) == nullptr) {
            fmt::print(stderr, "unknown --skip-period: {}\n", id);
            return 1;
        }
    }
    return 0;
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
        periods.push_back(json{
            {"id", period.id}, {"duration_ns", period.duration_ns}, {"native", period.native}});
    }
    return periods;
}

nlohmann::json plan_json(const std::vector<ArchiveContract>& contracts, bool list_symbols) {
    std::map<std::string, std::size_t> kinds;
    for (const auto& contract : contracts) {
        ++kinds[contract.kind];
    }
    std::size_t native_periods  = 0;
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
        {"derived", {{"10m", "5m"}, {"1M", "1d"}, {"3M", "1M"}, {"12M", "1M"}}},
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
    auto      cfg = effective_config(options);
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

    auto      cfg = effective_config(options);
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
    auto      cfg = effective_config(options);
    ArchiveDb db(cfg.db);
    if (open_initialized(db) != 0) {
        return 1;
    }
    const int64_t before =
        options.before_ns > 0 ? options.before_ns : std::numeric_limits<int64_t>::max();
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
    auto      cfg = effective_config(options);
    ArchiveDb db(cfg.db);
    if (open_initialized(db) != 0) {
        return 1;
    }
    fmt::print("{}\n", db.status_json().dump(2));
    return 0;
}

namespace {

int64_t wall_now_ns() {
    return std::chrono::duration_cast<std::chrono::nanoseconds>(
               std::chrono::system_clock::now().time_since_epoch())
        .count();
}

struct BackfillReport {
    std::string symbol;
    std::string period;
    int64_t     duration_ns      = 0;
    int64_t     earliest_ns      = 0;
    int64_t     latest_ns        = 0;
    std::size_t pages            = 0;
    std::size_t bars             = 0;
    std::size_t changed          = 0;
    bool        skipped          = false;
    bool        history_complete = false;
    std::string status           = "ok";
    std::string error;
};

bool same_bar(const KlineBar& a, const KlineBar& b) {
    return a.datetime == b.datetime && a.open == b.open && a.high == b.high && a.low == b.low &&
           a.close == b.close && a.volume == b.volume && a.open_oi == b.open_oi &&
           a.close_oi == b.close_oi;
}

asio::awaitable<BackfillReport> backfill_series(ArchiveDb&       db,
                                                TqHistoryClient& client,
                                                std::string      symbol,
                                                std::string      period,
                                                int64_t          duration_ns,
                                                int              limit,
                                                int              max_pages,
                                                bool             refresh,
                                                int              retries,
                                                int              retry_delay_ms) {
    BackfillReport report;
    report.symbol      = std::move(symbol);
    report.period      = std::move(period);
    report.duration_ns = duration_ns;

    auto existing = db.series_state(report.symbol, duration_ns);
    if (!existing) {
        report.status = "error";
        report.error  = existing.error();
        co_return report;
    }
    report.earliest_ns      = existing->earliest_ns;
    report.latest_ns        = existing->latest_ns;
    report.history_complete = existing->history_complete;

    // 深度回溯已经确认到底：不再请求远端。
    if (!refresh && existing->history_complete) {
        report.skipped = true;
        report.status  = "complete";
        co_return report;
    }

    const int64_t now = wall_now_ns();
    int64_t       before =
        refresh || existing->earliest_ns == 0 ? now + duration_ns : existing->earliest_ns;

    // 增量刷新时先取本地最新窗口，远程页只落库新增/修订的 bar。
    std::map<int64_t, KlineBar> local_latest;
    if (refresh) {
        auto local_page = db.page_before(report.symbol, duration_ns, now + duration_ns, 2000);
        if (!local_page) {
            report.status = "error";
            report.error  = local_page.error();
            co_return report;
        }
        for (const auto& bar : local_page->bars) {
            local_latest[bar.datetime] = bar;
        }
    }

    const int effective_max_pages = max_pages > 0 ? max_pages : 100000;
    bool      partial             = false;
    bool      history_complete    = existing->history_complete;
    int       failed_attempts     = 0;
    while (report.pages < static_cast<std::size_t>(effective_max_pages)) {
        // 统一走批量接口的单 symbol 分支：TQ 在历史边界对单合约 fetch 可能
        // 先长时间挂起再超时，而对同样的 set_chart 走 BatchPage 会立即返回空页。
        // 这样既避免每个 series 在底部多等一个读超时，也复用已验证的多合约解析。
        std::expected<TqHistoryClient::Page, std::string> page =
            std::unexpected("empty batch response");
        auto batch = co_await client.fetch_many(
            std::vector<std::string>{report.symbol}, duration_ns, before, limit);
        if (batch) {
            auto found = batch->pages.find(report.symbol);
            if (found != batch->pages.end()) {
                page.emplace(std::move(found->second));
            }
        } else {
            page = std::unexpected(batch.error());
        }
        if (!page) {
            if (failed_attempts < retries) {
                const auto wait_ms =
                    static_cast<int64_t>(retry_delay_ms) * (1LL << std::min(failed_attempts, 6));
                SPDLOG_WARN("[archive] {} {} fetch failed (attempt {}), retry in {} ms: {}",
                            report.symbol,
                            report.period,
                            failed_attempts + 1,
                            wait_ms,
                            page.error());
                ++failed_attempts;
                asio::steady_timer timer(co_await asio::this_coro::executor);
                timer.expires_after(std::chrono::milliseconds(wait_ms));
                co_await timer.async_wait(asio::use_awaitable);
                continue;
            }
            report.status = "error";
            report.error  = page.error();
            break;
        }
        failed_attempts = 0;
        if (page->bars.empty()) {
            if (!refresh) {
                history_complete = true;
            }
            break;
        }

        std::vector<KlineBar> changed;
        changed.reserve(page->bars.size());
        for (const auto& bar : page->bars) {
            if (refresh) {
                auto it = local_latest.find(bar.datetime);
                if (it == local_latest.end() || !same_bar(it->second, bar)) {
                    changed.push_back(bar);
                }
            } else {
                changed.push_back(bar);
            }
            if (report.earliest_ns == 0 || bar.datetime < report.earliest_ns) {
                report.earliest_ns = bar.datetime;
            }
            if (bar.datetime > report.latest_ns) {
                report.latest_ns = bar.datetime;
            }
        }
        report.bars += page->bars.size();
        report.changed += changed.size();
        if (!changed.empty()) {
            std::string error;
            if (!db.upsert_bars(report.symbol, duration_ns, changed, "tq", error)) {
                report.status = "error";
                report.error  = error;
                break;
            }
        }
        ++report.pages;
        before = page->bars.front().datetime;
        if (!page->has_more) {
            if (!refresh) {
                history_complete = true;
            }
            break;
        }
        if (refresh && changed.empty()) {
            // 最新窗口与本地一致：已经追平，不需要继续向历史翻。
            break;
        }
        if (report.pages >= static_cast<std::size_t>(effective_max_pages)) {
            partial = true;
            break;
        }
    }

    ArchiveSeriesState state;
    state.symbol             = report.symbol;
    state.duration_ns        = duration_ns;
    state.earliest_ns        = report.earliest_ns;
    state.latest_ns          = report.latest_ns;
    state.complete_before_ns = before;
    state.history_complete   = history_complete;
    state.last_probe_ns      = wall_now_ns();
    state.status             = report.status == "error"
                                   ? "error"
                                   : (history_complete ? "complete" : (partial ? "partial" : "ok"));
    state.last_error         = report.error;
    state.last_run_ns        = wall_now_ns();
    report.history_complete  = history_complete;
    std::string state_error;
    if (!db.upsert_state(state, state_error) && report.error.empty()) {
        report.status = "error";
        report.error  = "state update failed: " + state_error;
    }
    co_return report;
}

} // namespace

int command_backfill(const Options& options) {
    auto cfg = effective_config(options);
    if (validate_skip_periods(options) != 0) {
        return 1;
    }
    if (!options.all && (options.symbol.empty() || options.period.empty())) {
        fmt::print(stderr, "backfill requires --symbol and --period, or --all\n");
        return 1;
    }
    if (!options.all) {
        const auto duration = period_duration(options.period);
        if (duration == 0) {
            fmt::print(stderr, "unknown period: {}\n", options.period);
            return 1;
        }
        const auto* period = find_period(options.period);
        if (period == nullptr || !period->native) {
            fmt::print(
                stderr, "period {} is derived; backfill its source period first\n", options.period);
            return 1;
        }
        if (period_is_skipped(options, period->id)) {
            fmt::print(stderr, "period {} is skipped by --skip-period\n", period->id);
            return 0;
        }
    }

    ArchiveDb db(cfg.db);
    if (open_initialized(db) != 0) {
        return 1;
    }

    struct Job {
        std::string symbol;
        std::string period;
        int64_t     duration_ns = 0;
    };
    std::vector<Job> jobs;
    if (options.all) {
        auto universe = load_symbol_universe(cfg.symbols_file);
        if (!universe) {
            fmt::print(stderr, "{}\n", universe.error());
            return 1;
        }
        std::size_t count = 0;
        for (const auto& contract : *universe) {
            if (options.priority && contract.kind != "FUTURE_CONT" &&
                contract.kind != "FUTURE_INDEX") {
                continue;
            }
            if (options.max_symbols > 0 && count >= static_cast<std::size_t>(options.max_symbols)) {
                break;
            }
            ++count;
            for (const auto& period : kArchivePeriods) {
                if (period.native && !period_is_skipped(options, period.id)) {
                    jobs.push_back(
                        Job{contract.symbol, std::string(period.id), period.duration_ns});
                }
            }
        }
    } else {
        jobs.push_back(Job{options.symbol, options.period, period_duration(options.period)});
    }

    auto tq_options = make_tq_options(cfg);

    asio::io_context io;
    const int        limit        = std::max(1, options.limit);
    const int        max_pages    = options.max_pages;
    const bool       refresh      = options.refresh;
    int              worker_count = std::clamp(options.workers, 1, 32);
    if (!tq_options.proxies.empty() && worker_count > static_cast<int>(tq_options.proxies.size())) {
        SPDLOG_WARN("[archive] cap workers {} -> {} to keep one proxy per worker",
                    worker_count,
                    tq_options.proxies.size());
        worker_count = static_cast<int>(tq_options.proxies.size());
    }
    std::vector<nlohmann::json> results(jobs.size());
    std::atomic<std::size_t>    next_job{0};
    std::atomic<int>            failed{0};
    std::atomic<uint64_t>       total_requests{0};

    std::vector<std::future<void>> workers;
    workers.reserve(static_cast<std::size_t>(worker_count));
    for (int worker = 0; worker < worker_count; ++worker) {
        workers.push_back(asio::co_spawn(
            io,
            [&, worker]() -> asio::awaitable<void> {
                auto worker_options = tq_options;
                if (!worker_options.proxies.empty()) {
                    worker_options.proxy_index =
                        static_cast<std::size_t>(worker) % worker_options.proxies.size();
                }
                TqHistoryClient client(io.get_executor(), std::move(worker_options));
                while (true) {
                    const auto index = next_job.fetch_add(1);
                    if (index >= jobs.size()) {
                        break;
                    }
                    const auto& job    = jobs[index];
                    auto        report = co_await backfill_series(db,
                                                                  client,
                                                                  job.symbol,
                                                                  job.period,
                                                                  job.duration_ns,
                                                                  limit,
                                                                  max_pages,
                                                                  refresh,
                                                                  options.retries,
                                                                  options.retry_delay_ms);
                    if (report.status == "error") {
                        ++failed;
                    }
                    results[index] = json{{"symbol", report.symbol},
                                          {"period", report.period},
                                          {"duration_ns", report.duration_ns},
                                          {"pages", report.pages},
                                          {"bars", report.bars},
                                          {"changed", report.changed},
                                          {"skipped", report.skipped},
                                          {"history_complete", report.history_complete},
                                          {"earliest_ns", report.earliest_ns},
                                          {"latest_ns", report.latest_ns},
                                          {"status", report.status},
                                          {"error", report.error}};
                    SPDLOG_INFO("[archive] backfill {} {} pages={} bars={} status={} {}",
                                report.symbol,
                                report.period,
                                report.pages,
                                report.bars,
                                report.status,
                                report.error);
                }
                const auto stats = client.stats();
                total_requests += stats.value("requests", uint64_t{0});
                co_await client.close();
            },
            asio::use_future));
    }
    io.run();
    for (auto& worker : workers) {
        worker.get();
    }
    nlohmann::json result_array = nlohmann::json::array();
    for (auto& result : results) {
        result_array.push_back(std::move(result));
    }
    const auto output = json{{"ok", failed.load() == 0},
                             {"jobs", jobs.size()},
                             {"workers", worker_count},
                             {"failed", failed.load()},
                             {"requests", total_requests.load()},
                             {"results", std::move(result_array)}};
    fmt::print("{}\n", output.dump(2));
    return failed.load() == 0 ? 0 : 1;
}

int command_derive(const Options& options) {
    auto                     cfg = effective_config(options);
    std::vector<std::string> symbols;
    if (options.all) {
        auto universe = load_symbol_universe(cfg.symbols_file);
        if (!universe) {
            fmt::print(stderr, "{}\n", universe.error());
            return 1;
        }
        for (const auto& contract : *universe) {
            if (options.priority && contract.kind != "FUTURE_CONT" &&
                contract.kind != "FUTURE_INDEX") {
                continue;
            }
            if (options.max_symbols > 0 &&
                symbols.size() >= static_cast<std::size_t>(options.max_symbols)) {
                break;
            }
            symbols.push_back(contract.symbol);
        }
    } else {
        if (options.symbol.empty()) {
            fmt::print(stderr, "derive requires --symbol or --all\n");
            return 1;
        }
        symbols.push_back(options.symbol);
    }

    ArchiveDb db(cfg.db);
    if (open_initialized(db) != 0) {
        return 1;
    }

    struct DeriveSpec {
        const char* target;
        const char* source;
    };
    constexpr DeriveSpec specs[] = {
        {"1M", "1d"},
        {"10m", "5m"},
        {"3M", "1M"},
        {"12M", "1M"},
    };

    nlohmann::json results = nlohmann::json::array();
    int            failed  = 0;
    for (const auto& symbol : symbols) {
        for (const auto& spec : specs) {
            const auto target_duration = period_duration(spec.target);
            const auto source_duration = period_duration(spec.source);
            auto       source          = db.all_bars(symbol, source_duration);
            if (!source) {
                ++failed;
                results.push_back(json{{"symbol", symbol},
                                       {"period", spec.target},
                                       {"ok", false},
                                       {"error", source.error()}});
                continue;
            }
            auto derived = derive_bars(target_duration, *source);
            if (!derived) {
                ++failed;
                results.push_back(json{{"symbol", symbol},
                                       {"period", spec.target},
                                       {"ok", false},
                                       {"error", derived.error()}});
                continue;
            }
            std::string error;
            if (!db.upsert_bars(symbol, target_duration, *derived, "derived", error)) {
                ++failed;
                results.push_back(json{
                    {"symbol", symbol}, {"period", spec.target}, {"ok", false}, {"error", error}});
                continue;
            }
            ArchiveSeriesState state;
            state.symbol      = symbol;
            state.duration_ns = target_duration;
            state.earliest_ns = derived->empty() ? 0 : derived->front().datetime;
            state.latest_ns   = derived->empty() ? 0 : derived->back().datetime;
            state.status      = "ok";
            state.last_run_ns = wall_now_ns();
            if (!db.upsert_state(state, error)) {
                ++failed;
                results.push_back(json{
                    {"symbol", symbol}, {"period", spec.target}, {"ok", false}, {"error", error}});
                continue;
            }
            results.push_back(json{{"symbol", symbol},
                                   {"period", spec.target},
                                   {"source_period", spec.source},
                                   {"source_bars", source->size()},
                                   {"bars", derived->size()},
                                   {"ok", true}});
        }
    }
    fmt::print("{}\n",
               json{{"ok", failed == 0},
                    {"symbols", symbols.size()},
                    {"failed", failed},
                    {"results", results}}
                   .dump(2));
    return failed == 0 ? 0 : 1;
}

namespace {

std::string now_datetime_cst() {
    const auto now = std::chrono::system_clock::now() + std::chrono::hours(8);
    const auto t   = std::chrono::system_clock::to_time_t(now);
    std::tm    tm{};
    ::gmtime_r(&t, &tm);
    char out[32]{};
    std::strftime(out, sizeof(out), "%Y-%m-%d %H:%M:%S", &tm);
    return out;
}

std::string exchange_from_symbol(const std::string& symbol) {
    auto dot = symbol.find('.');
    if (dot != std::string::npos && symbol.find('@') == std::string::npos) {
        return symbol.substr(0, dot);
    }
    auto at = symbol.rfind('@');
    if (at != std::string::npos) {
        auto exchange_dot = symbol.find('.', at + 1);
        if (exchange_dot != std::string::npos) {
            return symbol.substr(at + 1, exchange_dot - at - 1);
        }
    }
    return "UNKNOWN";
}

double quote_number(const nlohmann::json& quote, const char* key) {
    auto it = quote.find(key);
    if (it == quote.end() || it->is_null() || !it->is_number()) {
        return kUnknownDouble;
    }
    return it->get<double>();
}

uint64_t quote_unsigned(const nlohmann::json& quote, const char* key) {
    auto it = quote.find(key);
    if (it == quote.end() || it->is_null() || !it->is_number()) {
        return 0;
    }
    return it->get<uint64_t>();
}

Tick tick_from_quote_json(const std::string& symbol, const nlohmann::json& quote) {
    Tick tick;
    tick.instrument_id  = symbol;
    tick.datetime       = quote.value("datetime", std::string{});
    tick.last_price     = quote_number(quote, "last_price");
    tick.highest        = quote_number(quote, "highest");
    tick.lowest         = quote_number(quote, "lowest");
    tick.open           = quote_number(quote, "open");
    tick.close          = quote_number(quote, "close");
    tick.pre_close      = quote_number(quote, "pre_close");
    tick.pre_settlement = quote_number(quote, "pre_settlement");
    tick.average        = quote_number(quote, "average");
    tick.turnover       = quote_number(quote, "turnover");
    tick.open_interest  = quote_number(quote, "open_interest");
    tick.volume         = quote_unsigned(quote, "volume");
    for (int i = 0; i < 5; ++i) {
        auto bid_price     = fmt::format("bid_price{}", i + 1);
        auto ask_price     = fmt::format("ask_price{}", i + 1);
        auto bid_vol       = fmt::format("bid_volume{}", i + 1);
        auto ask_vol       = fmt::format("ask_volume{}", i + 1);
        tick.bid_price[i]  = quote_number(quote, bid_price.c_str());
        tick.ask_price[i]  = quote_number(quote, ask_price.c_str());
        tick.bid_volume[i] = quote_unsigned(quote, bid_vol.c_str());
        tick.ask_volume[i] = quote_unsigned(quote, ask_vol.c_str());
    }
    return tick;
}

std::filesystem::path tick_partition_dir(const ArchiveConfig& cfg, const Tick& tick) {
    const std::string datetime = tick.datetime.size() >= 10 ? tick.datetime : now_datetime_cst();
    const std::string year     = datetime.substr(0, 4);
    const std::string month    = datetime.substr(5, 2);
    return cfg.ticks_dir / fmt::format("exchange={}", exchange_from_symbol(tick.instrument_id)) /
           fmt::format("year={}", year) / fmt::format("month={}", month);
}

struct TickBatch {
    std::vector<Tick> ticks;
    std::size_t       flushed = 0;
    uint64_t          seq     = 0;
};

bool flush_ticks(ArchiveDb& db, const ArchiveConfig& cfg, TickBatch& batch, std::string& error) {
    if (batch.ticks.empty()) {
        return true;
    }
    std::map<std::filesystem::path, std::vector<Tick>> groups;
    for (const auto& tick : batch.ticks) {
        groups[tick_partition_dir(cfg, tick)].push_back(tick);
    }
    const auto stamp = std::chrono::duration_cast<std::chrono::microseconds>(
                           std::chrono::system_clock::now().time_since_epoch())
                           .count();
    for (auto& [dir, ticks] : groups) {
        const auto path = dir / fmt::format("part-{}-{:06}.parquet", stamp, batch.seq++);
        if (!db.write_ticks_parquet(ticks, path, error)) {
            return false;
        }
        batch.flushed += ticks.size();
    }
    batch.ticks.clear();
    return true;
}

} // namespace

struct CollectSettings {
    int batch_size        = 2000;
    int flush_interval_ms = 5000;
    int max_ticks         = 0;
    int subscribe_chunk   = 200;
};

asio::awaitable<nlohmann::json> collect_ticks_coro(TqMdGateway&             md,
                                                   ArchiveDb&               db,
                                                   const ArchiveConfig&     cfg,
                                                   std::vector<std::string> symbols,
                                                   CollectSettings          settings,
                                                   std::atomic<bool>&       stopping,
                                                   asio::signal_set&        signals) {
    TickBatch   batch;
    std::string flush_error;
    co_await md.start();
    const auto chunk_size = static_cast<std::size_t>(std::max(1, settings.subscribe_chunk));
    for (std::size_t begin = 0; begin < symbols.size(); begin += chunk_size) {
        const auto               end = std::min(symbols.size(), begin + chunk_size);
        std::vector<std::string> chunk(symbols.begin() + static_cast<std::ptrdiff_t>(begin),
                                       symbols.begin() + static_cast<std::ptrdiff_t>(end));
        co_await md.subscribe(chunk);
    }
    const auto flush_interval =
        std::chrono::milliseconds(std::max(100, settings.flush_interval_ms));
    auto last_flush = std::chrono::steady_clock::now();
    while (!stopping.load()) {
        auto event = co_await md.output().async_receive();
        if (!event) {
            break;
        }
        if (event->kind == MarketDataEvent::Kind::Error) {
            SPDLOG_WARN("[archive] tick collector md error: {}", event->error_msg);
            continue;
        }
        if (event->kind != MarketDataEvent::Kind::Diff || !event->payload.contains("quotes") ||
            !event->payload["quotes"].is_object()) {
            continue;
        }
        for (const auto& [symbol, quote] : event->payload["quotes"].items()) {
            if (!quote.is_object()) {
                continue;
            }
            auto tick = tick_from_quote_json(symbol, quote);
            if (!tick_is_valid(tick)) {
                continue;
            }
            if (tick.datetime.empty()) {
                tick.datetime = now_datetime_cst();
            }
            batch.ticks.push_back(std::move(tick));
        }
        const auto now = std::chrono::steady_clock::now();
        if (batch.ticks.size() >= static_cast<std::size_t>(std::max(1, settings.batch_size)) ||
            now - last_flush >= flush_interval) {
            if (!flush_ticks(db, cfg, batch, flush_error)) {
                SPDLOG_ERROR("[archive] tick flush failed: {}", flush_error);
                stopping = true;
                break;
            }
            last_flush = now;
            SPDLOG_INFO("[archive] tick flushed total={}", batch.flushed);
        }
        if (settings.max_ticks > 0 &&
            batch.flushed + batch.ticks.size() >= static_cast<std::size_t>(settings.max_ticks)) {
            stopping = true;
            break;
        }
    }
    if (!flush_ticks(db, cfg, batch, flush_error)) {
        SPDLOG_ERROR("[archive] final tick flush failed: {}", flush_error);
    }
    signals.cancel();
    co_await md.stop();
    co_return json{{"ok", true},
                   {"symbols", symbols.size()},
                   {"ticks", batch.flushed},
                   {"flushed", batch.flushed},
                   {"ticks_dir", cfg.ticks_dir.string()}};
}

struct UpdatePeriodSpec {
    std::string id;
    int64_t     duration_ns = 0;
};

asio::awaitable<nlohmann::json> update_latest_batches(ArchiveDb&                    db,
                                                      TqHistoryClient&              client,
                                                      const Options&                options,
                                                      std::vector<std::string>      symbols,
                                                      std::vector<UpdatePeriodSpec> periods) {
    struct BatchJob {
        std::string              exchange;
        int64_t                  duration_ns = 0;
        std::string              period;
        std::vector<std::string> symbols;
    };
    std::vector<BatchJob> batches;
    for (const auto& period : periods) {
        std::map<std::string, std::vector<std::string>> by_exchange;
        for (const auto& symbol : symbols) {
            by_exchange[exchange_from_symbol(symbol)].push_back(symbol);
        }
        const std::size_t chunk = static_cast<std::size_t>(std::max(1, options.batch_symbols));
        for (auto& [exchange, group] : by_exchange) {
            for (std::size_t begin = 0; begin < group.size(); begin += chunk) {
                const auto end = std::min(group.size(), begin + chunk);
                BatchJob   job;
                job.exchange    = exchange;
                job.duration_ns = period.duration_ns;
                job.period      = period.id;
                job.symbols.assign(group.begin() + static_cast<std::ptrdiff_t>(begin),
                                   group.begin() + static_cast<std::ptrdiff_t>(end));
                batches.push_back(std::move(job));
            }
        }
    }

    const int64_t  now           = wall_now_ns();
    nlohmann::json results       = nlohmann::json::array();
    int            failed        = 0;
    int            changed_total = 0;
    for (const auto& batch : batches) {
        std::expected<TqHistoryClient::BatchPage, std::string> page =
            std::unexpected("not fetched");
        int attempts = 0;
        while (attempts <= options.retries) {
            page = co_await client.fetch_many(
                batch.symbols, batch.duration_ns, now + batch.duration_ns, 2000);
            if (page) {
                break;
            }
            ++attempts;
            if (attempts > options.retries) {
                break;
            }
            asio::steady_timer timer(co_await asio::this_coro::executor);
            timer.expires_after(std::chrono::milliseconds(
                static_cast<int64_t>(options.retry_delay_ms) * (1LL << std::min(attempts - 1, 6))));
            co_await timer.async_wait(asio::use_awaitable);
        }
        if (!page) {
            ++failed;
            for (const auto& symbol : batch.symbols) {
                results.push_back(json{{"symbol", symbol},
                                       {"period", batch.period},
                                       {"ok", false},
                                       {"error", page.error()}});
            }
            continue;
        }

        for (const auto& symbol : batch.symbols) {
            auto found = page->pages.find(symbol);
            if (found == page->pages.end()) {
                ++failed;
                results.push_back(json{{"symbol", symbol},
                                       {"period", batch.period},
                                       {"ok", false},
                                       {"error", "missing symbol in batch response"}});
                continue;
            }
            const auto& remote   = found->second;
            auto        existing = db.series_state(symbol, batch.duration_ns);
            if (!existing) {
                ++failed;
                results.push_back(json{{"symbol", symbol},
                                       {"period", batch.period},
                                       {"ok", false},
                                       {"error", existing.error()}});
                continue;
            }
            auto local_page =
                db.page_before(symbol, batch.duration_ns, now + batch.duration_ns, 2000);
            if (!local_page) {
                ++failed;
                results.push_back(json{{"symbol", symbol},
                                       {"period", batch.period},
                                       {"ok", false},
                                       {"error", local_page.error()}});
                continue;
            }
            std::map<int64_t, KlineBar> local;
            for (const auto& bar : local_page->bars) {
                local[bar.datetime] = bar;
            }
            std::vector<KlineBar> changed;
            for (const auto& bar : remote.bars) {
                auto it = local.find(bar.datetime);
                if (it == local.end() || !same_bar(it->second, bar)) {
                    changed.push_back(bar);
                }
            }

            std::string error;
            if (!changed.empty() &&
                !db.upsert_bars(symbol, batch.duration_ns, changed, "tq", error)) {
                ++failed;
                results.push_back(json{
                    {"symbol", symbol}, {"period", batch.period}, {"ok", false}, {"error", error}});
                continue;
            }

            ArchiveSeriesState state;
            state.symbol      = symbol;
            state.duration_ns = batch.duration_ns;
            state.earliest_ns = existing->earliest_ns;
            state.latest_ns   = existing->latest_ns;
            for (const auto& bar : remote.bars) {
                if (state.earliest_ns == 0 || bar.datetime < state.earliest_ns) {
                    state.earliest_ns = bar.datetime;
                }
                if (bar.datetime > state.latest_ns) {
                    state.latest_ns = bar.datetime;
                }
            }
            state.complete_before_ns = existing->complete_before_ns;
            state.history_complete   = existing->history_complete;
            state.last_probe_ns      = wall_now_ns();
            state.status             = "ok";
            state.last_error.clear();
            state.last_run_ns = wall_now_ns();
            if (!db.upsert_state(state, error)) {
                ++failed;
                results.push_back(json{
                    {"symbol", symbol}, {"period", batch.period}, {"ok", false}, {"error", error}});
                continue;
            }
            changed_total += static_cast<int>(changed.size());
            results.push_back(json{{"symbol", symbol},
                                   {"period", batch.period},
                                   {"exchange", batch.exchange},
                                   {"fetched", remote.bars.size()},
                                   {"changed", changed.size()},
                                   {"ok", true}});
        }
    }
    co_return json{{"ok", failed == 0},
                   {"batches", batches.size()},
                   {"jobs", results.size()},
                   {"failed", failed},
                   {"changed", changed_total},
                   {"results", std::move(results)}};
}

int command_update(const Options& options) {
    auto cfg = effective_config(options);
    if (validate_skip_periods(options) != 0) {
        return 1;
    }

    std::vector<std::string> symbols = options.collect_symbols;
    if (options.all) {
        auto universe = load_symbol_universe(cfg.symbols_file);
        if (!universe) {
            fmt::print(stderr, "{}\n", universe.error());
            return 1;
        }
        for (const auto& contract : *universe) {
            if (options.priority && contract.kind != "FUTURE_CONT" &&
                contract.kind != "FUTURE_INDEX") {
                continue;
            }
            if (options.max_symbols > 0 &&
                symbols.size() >= static_cast<std::size_t>(options.max_symbols)) {
                break;
            }
            symbols.push_back(contract.symbol);
        }
    }
    if (symbols.empty()) {
        fmt::print(stderr, "update requires --symbol or --all\n");
        return 1;
    }

    struct PeriodSpec {
        std::string id;
        int64_t     duration_ns = 0;
    };
    std::vector<PeriodSpec> periods;
    if (!options.period.empty()) {
        const auto  duration = period_duration(options.period);
        const auto* period   = find_period(options.period);
        if (duration == 0 || period == nullptr || !period->native) {
            fmt::print(stderr, "update requires a native period, got {}\n", options.period);
            return 1;
        }
        if (period_is_skipped(options, period->id)) {
            fmt::print(stderr, "period {} is skipped by --skip-period\n", period->id);
            return 0;
        }
        periods.push_back({std::string(period->id), duration});
    } else {
        for (const auto& period : kArchivePeriods) {
            if (period.native && !period_is_skipped(options, period.id)) {
                periods.push_back({std::string(period.id), period.duration_ns});
            }
        }
    }

    // TQ 多合约 K 线按第一个合约的交易时间轴对齐；按交易所分组，避免跨 session 混批。
    struct BatchJob {
        std::string              exchange;
        int64_t                  duration_ns = 0;
        std::string              period;
        std::vector<std::string> symbols;
    };
    std::vector<BatchJob> batches;
    for (const auto& period : periods) {
        std::map<std::string, std::vector<std::string>> by_exchange;
        for (const auto& symbol : symbols) {
            by_exchange[exchange_from_symbol(symbol)].push_back(symbol);
        }
        const std::size_t chunk = static_cast<std::size_t>(std::max(1, options.batch_symbols));
        for (auto& [exchange, group] : by_exchange) {
            for (std::size_t begin = 0; begin < group.size(); begin += chunk) {
                const auto end = std::min(group.size(), begin + chunk);
                BatchJob   job;
                job.exchange    = exchange;
                job.duration_ns = period.duration_ns;
                job.period      = period.id;
                job.symbols.assign(group.begin() + static_cast<std::ptrdiff_t>(begin),
                                   group.begin() + static_cast<std::ptrdiff_t>(end));
                batches.push_back(std::move(job));
            }
        }
    }

    ArchiveDb db(cfg.db);
    if (open_initialized(db) != 0) {
        return 1;
    }

    auto tq_options = make_tq_options(cfg);

    asio::io_context io;
    TqHistoryClient  client(io.get_executor(), tq_options);
    const int64_t    now = wall_now_ns();

    auto future = asio::co_spawn(
        io,
        [&]() -> asio::awaitable<nlohmann::json> {
            nlohmann::json results       = nlohmann::json::array();
            int            failed        = 0;
            int            changed_total = 0;
            for (const auto& batch : batches) {
                std::expected<TqHistoryClient::BatchPage, std::string> page =
                    std::unexpected("not fetched");
                int attempts = 0;
                while (attempts <= options.retries) {
                    page = co_await client.fetch_many(
                        batch.symbols, batch.duration_ns, now + batch.duration_ns, 2000);
                    if (page) {
                        break;
                    }
                    ++attempts;
                    if (attempts > options.retries) {
                        break;
                    }
                    asio::steady_timer timer(co_await asio::this_coro::executor);
                    timer.expires_after(
                        std::chrono::milliseconds(static_cast<int64_t>(options.retry_delay_ms) *
                                                  (1LL << std::min(attempts - 1, 6))));
                    co_await timer.async_wait(asio::use_awaitable);
                }
                if (!page) {
                    ++failed;
                    for (const auto& symbol : batch.symbols) {
                        results.push_back(json{{"symbol", symbol},
                                               {"period", batch.period},
                                               {"ok", false},
                                               {"error", page.error()}});
                    }
                    continue;
                }

                for (const auto& symbol : batch.symbols) {
                    auto found = page->pages.find(symbol);
                    if (found == page->pages.end()) {
                        ++failed;
                        results.push_back(json{{"symbol", symbol},
                                               {"period", batch.period},
                                               {"ok", false},
                                               {"error", "missing symbol in batch response"}});
                        continue;
                    }
                    const auto& remote = found->second;

                    auto existing = db.series_state(symbol, batch.duration_ns);
                    if (!existing) {
                        ++failed;
                        results.push_back(json{{"symbol", symbol},
                                               {"period", batch.period},
                                               {"ok", false},
                                               {"error", existing.error()}});
                        continue;
                    }
                    auto local_page =
                        db.page_before(symbol, batch.duration_ns, now + batch.duration_ns, 2000);
                    if (!local_page) {
                        ++failed;
                        results.push_back(json{{"symbol", symbol},
                                               {"period", batch.period},
                                               {"ok", false},
                                               {"error", local_page.error()}});
                        continue;
                    }
                    std::map<int64_t, KlineBar> local;
                    for (const auto& bar : local_page->bars) {
                        local[bar.datetime] = bar;
                    }
                    std::vector<KlineBar> changed;
                    for (const auto& bar : remote.bars) {
                        auto it = local.find(bar.datetime);
                        if (it == local.end() || !same_bar(it->second, bar)) {
                            changed.push_back(bar);
                        }
                    }

                    std::string error;
                    if (!changed.empty() &&
                        !db.upsert_bars(symbol, batch.duration_ns, changed, "tq", error)) {
                        ++failed;
                        results.push_back(json{{"symbol", symbol},
                                               {"period", batch.period},
                                               {"ok", false},
                                               {"error", error}});
                        continue;
                    }

                    ArchiveSeriesState state;
                    state.symbol      = symbol;
                    state.duration_ns = batch.duration_ns;
                    state.earliest_ns = existing->earliest_ns;
                    state.latest_ns   = existing->latest_ns;
                    for (const auto& bar : remote.bars) {
                        if (state.earliest_ns == 0 || bar.datetime < state.earliest_ns) {
                            state.earliest_ns = bar.datetime;
                        }
                        if (bar.datetime > state.latest_ns) {
                            state.latest_ns = bar.datetime;
                        }
                    }
                    state.complete_before_ns = existing->complete_before_ns;
                    state.history_complete   = existing->history_complete;
                    state.last_probe_ns      = wall_now_ns();
                    state.status             = "ok";
                    state.last_error.clear();
                    state.last_run_ns = wall_now_ns();
                    if (!db.upsert_state(state, error)) {
                        ++failed;
                        results.push_back(json{{"symbol", symbol},
                                               {"period", batch.period},
                                               {"ok", false},
                                               {"error", error}});
                        continue;
                    }
                    changed_total += static_cast<int>(changed.size());
                    results.push_back(json{{"symbol", symbol},
                                           {"period", batch.period},
                                           {"exchange", batch.exchange},
                                           {"fetched", remote.bars.size()},
                                           {"changed", changed.size()},
                                           {"ok", true}});
                }
            }
            co_await client.close();
            co_return json{{"ok", failed == 0},
                           {"batches", batches.size()},
                           {"jobs", results.size()},
                           {"failed", failed},
                           {"changed", changed_total},
                           {"requests", client.stats()},
                           {"results", std::move(results)}};
        },
        asio::use_future);
    io.run();
    try {
        const auto output = future.get();
        fmt::print("{}\n", output.dump(2));
        return output.value("failed", 0) == 0 ? 0 : 1;
    } catch (const std::exception& e) {
        fmt::print(stderr, "update failed: {}\n", e.what());
        return 1;
    }
}

int command_collect_ticks(const Options& options) {
    auto                     cfg     = effective_config(options);
    std::vector<std::string> symbols = options.collect_symbols;
    if (options.all) {
        auto universe = load_symbol_universe(cfg.symbols_file);
        if (!universe) {
            fmt::print(stderr, "{}\n", universe.error());
            return 1;
        }
        for (const auto& contract : *universe) {
            symbols.push_back(contract.symbol);
        }
    }
    if (symbols.empty()) {
        fmt::print(stderr, "collect-ticks requires --symbol or --all\n");
        return 1;
    }

    ArchiveDb db(cfg.db);
    if (open_initialized(db) != 0) {
        return 1;
    }

    asio::io_context  io;
    TqMdGateway       md(io.get_executor(), cfg.tq_host, cfg.tq_port, cfg.tq_path, cfg.tq_ca_file);
    asio::signal_set  signals(io, SIGINT, SIGTERM);
    std::atomic<bool> stopping{false};

    CollectSettings settings;
    settings.batch_size        = options.batch_size;
    settings.flush_interval_ms = options.flush_interval_ms;
    settings.max_ticks         = options.max_ticks;
    settings.subscribe_chunk   = options.subscribe_chunk;

    auto collector = asio::co_spawn(
        io,
        [&]() -> asio::awaitable<nlohmann::json> {
            co_return co_await collect_ticks_coro(
                md, db, cfg, symbols, settings, stopping, signals);
        },
        asio::use_future);

    auto signal_task = asio::co_spawn(
        io,
        [&]() -> asio::awaitable<void> {
            co_await signals.async_wait(asio::use_awaitable);
            stopping = true;
            co_await md.stop();
        },
        asio::use_future);

    io.run();
    try {
        const auto report = collector.get();
        // signal_task 已在 collector 结束时 cancel；其 future 不参与结果判断。
        signal_task.wait();
        fmt::print("{}\n", report.dump(2));
        return 0;
    } catch (const std::exception& e) {
        fmt::print(stderr, "collect-ticks failed: {}\n", e.what());
        return 1;
    }
}

int command_fetch_one(const Options& options) {
    if (options.symbol.empty() || options.period.empty()) {
        fmt::print(stderr, "fetch-one requires --symbol and --period\n");
        return 1;
    }
    const auto duration = period_duration(options.period);
    if (duration == 0) {
        fmt::print(stderr, "unknown period: {}\n", options.period);
        return 1;
    }
    auto cfg        = effective_config(options);
    auto tq_options = make_tq_options(cfg);

    asio::io_context  io;
    TqHistoryClient   client(io.get_executor(), tq_options);
    const std::string symbol = options.symbol;
    const int64_t     before = options.before_ns > 0 ? options.before_ns : wall_now_ns() + duration;
    auto              future = asio::co_spawn(
        io,
        [&]() -> asio::awaitable<nlohmann::json> {
            auto page = co_await client.fetch(symbol, duration, before, 2000);
            if (!page) {
                co_return json{{"ok", false}, {"error", page.error()}};
            }
            co_await client.close();
            co_return json{{"ok", true},
                           {"symbol", symbol},
                           {"bars", page->bars.size()},
                           {"has_more", page->has_more},
                           {"first", page->bars.empty() ? 0 : page->bars.front().datetime},
                           {"last", page->bars.empty() ? 0 : page->bars.back().datetime},
                           {"stats", client.stats()}};
        },
        asio::use_future);
    io.run();
    try {
        const auto output = future.get();
        fmt::print("{}\n", output.dump(2));
        return output.value("ok", false) ? 0 : 1;
    } catch (const std::exception& e) {
        fmt::print(stderr, "fetch-one failed: {}\n", e.what());
        return 1;
    }
}

int command_fetch_many(const Options& options) {
    if (options.collect_symbols.empty() || options.period.empty()) {
        fmt::print(stderr, "fetch-many requires repeated --symbol and --period\n");
        return 1;
    }
    const auto duration = period_duration(options.period);
    if (duration == 0) {
        fmt::print(stderr, "unknown period: {}\n", options.period);
        return 1;
    }
    auto cfg = effective_config(options);

    auto tq_options = make_tq_options(cfg);

    asio::io_context io;
    TqHistoryClient  client(io.get_executor(), tq_options);
    const auto       symbols = options.collect_symbols;
    const int64_t    before  = options.before_ns > 0 ? options.before_ns : wall_now_ns() + duration;
    auto             future  = asio::co_spawn(
        io,
        [&]() -> asio::awaitable<nlohmann::json> {
            auto page = co_await client.fetch_many(symbols, duration, before, 2000);
            if (!page) {
                co_return json{{"ok", false}, {"error", page.error()}};
            }
            nlohmann::json pages = nlohmann::json::object();
            for (const auto& [symbol, value] : page->pages) {
                pages[symbol] =
                    json{{"bars", value.bars.size()},
                         {"has_more", value.has_more},
                         {"first", value.bars.empty() ? 0 : value.bars.front().datetime},
                         {"last", value.bars.empty() ? 0 : value.bars.back().datetime}};
            }
            co_await client.close();
            co_return json{{"ok", true}, {"symbols", symbols.size()}, {"pages", pages}};
        },
        asio::use_future);
    io.run();
    try {
        const auto output = future.get();
        fmt::print("{}\n", output.dump(2));
        return output.value("ok", false) ? 0 : 1;
    } catch (const std::exception& e) {
        fmt::print(stderr, "fetch-many failed: {}\n", e.what());
        return 1;
    }
}

int command_coverage(const Options& options) {
    if (options.symbol.empty() || options.period.empty()) {
        fmt::print(stderr, "coverage requires --symbol and --period\n");
        return 1;
    }
    const auto duration = period_duration(options.period);
    if (duration == 0) {
        fmt::print(stderr, "unknown period: {}\n", options.period);
        return 1;
    }
    auto      cfg = effective_config(options);
    ArchiveDb db(cfg.db);
    if (open_initialized(db) != 0) {
        return 1;
    }
    auto state = db.series_state(options.symbol, duration);
    if (!state) {
        fmt::print(stderr, "coverage failed: {}\n", state.error());
        return 1;
    }
    fmt::print("{}\n",
               json{{"symbol", state->symbol},
                    {"period", options.period},
                    {"duration_ns", state->duration_ns},
                    {"earliest_ns", state->earliest_ns},
                    {"latest_ns", state->latest_ns},
                    {"complete_before_ns", state->complete_before_ns},
                    {"history_complete", state->history_complete},
                    {"last_probe_ns", state->last_probe_ns},
                    {"status", state->status},
                    {"last_error", state->last_error},
                    {"last_run_ns", state->last_run_ns}}
                   .dump(2));
    return 0;
}

int command_query_ticks(const Options& options) {
    if (options.symbol.empty()) {
        fmt::print(stderr, "query-ticks requires --symbol\n");
        return 1;
    }
    auto      cfg = effective_config(options);
    ArchiveDb db(cfg.db);
    if (open_initialized(db) != 0) {
        return 1;
    }
    auto ticks = db.read_ticks(cfg.ticks_dir, options.symbol, options.limit);
    if (!ticks) {
        fmt::print(stderr, "query ticks failed: {}\n", ticks.error());
        return 1;
    }
    nlohmann::json items = nlohmann::json::array();
    for (const auto& tick : *ticks) {
        items.push_back(tick);
    }
    fmt::print("{}\n", json{{"symbol", options.symbol}, {"ticks", std::move(items)}}.dump(2));
    return 0;
}

int command_serve(const Options& options) {
    auto      cfg = effective_config(options);
    ArchiveDb db(cfg.db);
    if (open_initialized(db) != 0) {
        return 1;
    }
    ArchiveHttpServer server(db, cfg.bind, cfg.port, cfg.token, cfg.ticks_dir);
    std::string       error;
    if (!server.listen(error)) {
        fmt::print(stderr, "archive listen failed: {}\n", error);
        return 1;
    }
    fmt::print("archive listening on http://{}:{}\n", cfg.bind, server.port());

    if (!options.serve_collect) {
        server.run();
        return 0;
    }

    std::vector<std::string> symbols = options.collect_symbols;
    if (options.all) {
        auto universe = load_symbol_universe(cfg.symbols_file);
        if (!universe) {
            fmt::print(stderr, "{}\n", universe.error());
            return 1;
        }
        for (const auto& contract : *universe) {
            symbols.push_back(contract.symbol);
        }
    }
    if (symbols.empty()) {
        fmt::print(stderr, "serve --collect-ticks requires --symbol or --all\n");
        return 1;
    }

    std::thread server_thread([&] { server.run(); });

    asio::io_context  io;
    TqMdGateway       md(io.get_executor(), cfg.tq_host, cfg.tq_port, cfg.tq_path, cfg.tq_ca_file);
    asio::signal_set  signals(io, SIGINT, SIGTERM);
    std::atomic<bool> stopping{false};
    CollectSettings   settings;
    settings.batch_size        = options.batch_size;
    settings.flush_interval_ms = options.flush_interval_ms;
    settings.max_ticks         = options.max_ticks;
    settings.subscribe_chunk   = options.subscribe_chunk;

    auto collector = asio::co_spawn(
        io,
        [&]() -> asio::awaitable<nlohmann::json> {
            co_return co_await collect_ticks_coro(
                md, db, cfg, symbols, settings, stopping, signals);
        },
        asio::use_future);
    auto signal_task = asio::co_spawn(
        io,
        [&]() -> asio::awaitable<void> {
            co_await signals.async_wait(asio::use_awaitable);
            stopping = true;
            co_await md.stop();
        },
        asio::use_future);
    io.run();

    server.stop();
    server_thread.join();
    try {
        const auto report = collector.get();
        signal_task.wait();
        fmt::print("{}\n", report.dump(2));
        return 0;
    } catch (const std::exception& e) {
        fmt::print(stderr, "serve collector failed: {}\n", e.what());
        return 1;
    }
}

int command_daemon(const Options& options) {
    auto cfg = effective_config(options);
    if (validate_skip_periods(options) != 0) {
        return 1;
    }

    std::vector<std::string> symbols = options.collect_symbols;
    if (options.all || symbols.empty()) {
        auto universe = load_symbol_universe(cfg.symbols_file);
        if (!universe) {
            fmt::print(stderr, "{}\n", universe.error());
            return 1;
        }
        for (const auto& contract : *universe) {
            if (options.priority && contract.kind != "FUTURE_CONT" &&
                contract.kind != "FUTURE_INDEX") {
                continue;
            }
            symbols.push_back(contract.symbol);
        }
    }
    if (symbols.empty()) {
        fmt::print(stderr, "daemon requires --symbol or --all\n");
        return 1;
    }

    std::vector<UpdatePeriodSpec> periods;
    if (!options.period.empty()) {
        const auto  duration = period_duration(options.period);
        const auto* period   = find_period(options.period);
        if (duration == 0 || period == nullptr || !period->native) {
            fmt::print(stderr, "daemon requires a native --period, got {}\n", options.period);
            return 1;
        }
        if (!period_is_skipped(options, period->id)) {
            periods.push_back({std::string(period->id), duration});
        }
    } else {
        for (const auto& period : kArchivePeriods) {
            if (period.native && !period_is_skipped(options, period.id)) {
                periods.push_back({std::string(period.id), period.duration_ns});
            }
        }
    }

    ArchiveDb db(cfg.db);
    if (open_initialized(db) != 0) {
        return 1;
    }
    ArchiveHttpServer server(db, cfg.bind, cfg.port, cfg.token, cfg.ticks_dir);
    std::string       error;
    if (!server.listen(error)) {
        fmt::print(stderr, "archive daemon listen failed: {}\n", error);
        return 1;
    }
    fmt::print("archive daemon listening on http://{}:{}\n", cfg.bind, server.port());

    std::thread server_thread([&] { server.run(); });

    asio::io_context  io;
    TqHistoryClient   history_client(io.get_executor(), make_tq_options(cfg));
    asio::signal_set  signals(io, SIGINT, SIGTERM);
    auto              update_timer = std::make_shared<asio::steady_timer>(io);
    std::atomic<bool> stopping{false};

    auto stop_task = asio::co_spawn(
        io,
        [&]() -> asio::awaitable<void> {
            co_await signals.async_wait(asio::use_awaitable);
            stopping = true;
            update_timer->cancel();
            co_await history_client.close();
        },
        asio::use_future);

    auto update_task = asio::co_spawn(
        io,
        [&]() -> asio::awaitable<void> {
            bool first = true;
            while (!stopping.load()) {
                if (!periods.empty() && (!first || !options.skip_initial_update)) {
                    auto report = co_await update_latest_batches(
                        db, history_client, options, symbols, periods);
                    SPDLOG_INFO("[archive] daemon update finished: {}", report.dump());
                }
                first = false;
                if (options.update_interval_seconds <= 0) {
                    break;
                }
                update_timer->expires_after(
                    std::chrono::seconds(std::max(1, options.update_interval_seconds)));
                boost::system::error_code timer_ec;
                co_await update_timer->async_wait(
                    asio::redirect_error(asio::use_awaitable, timer_ec));
                if (timer_ec || stopping.load()) {
                    break;
                }
            }
        },
        asio::use_future);

    std::unique_ptr<TqMdGateway>      tick_md;
    std::shared_ptr<asio::signal_set> tick_signals;
    std::future<nlohmann::json>       tick_task;
    if (options.serve_collect) {
        tick_signals = std::make_shared<asio::signal_set>(io, SIGINT, SIGTERM);
        tick_md      = std::make_unique<TqMdGateway>(
            io.get_executor(), cfg.tq_host, cfg.tq_port, cfg.tq_path, cfg.tq_ca_file);
        CollectSettings settings;
        settings.batch_size        = options.batch_size;
        settings.flush_interval_ms = options.flush_interval_ms;
        settings.max_ticks         = options.max_ticks;
        settings.subscribe_chunk   = options.subscribe_chunk;
        tick_task                  = asio::co_spawn(
            io,
            [&]() -> asio::awaitable<nlohmann::json> {
                co_return co_await collect_ticks_coro(
                    *tick_md, db, cfg, symbols, settings, stopping, *tick_signals);
            },
            asio::use_future);
    }

    io.run();
    stopping = true;
    signals.cancel();
    update_timer->cancel();
    server.stop();
    server_thread.join();

    std::string failure;
    try {
        stop_task.wait();
        update_task.wait();
        if (tick_task.valid()) {
            tick_task.wait();
        }
    } catch (const std::exception& e) {
        failure = e.what();
    }
    if (!failure.empty()) {
        fmt::print(stderr, "archive daemon failed: {}\n", failure);
        return 1;
    }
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

    auto* init_cmd     = app.add_subcommand("init", "Create archive DuckDB schema");
    auto* plan_cmd     = app.add_subcommand("plan", "Print archive symbol/period plan");
    auto* import_cmd   = app.add_subcommand("import", "Import bars from a JSON file");
    auto* query_cmd    = app.add_subcommand("query", "Query archived bars");
    auto* status_cmd   = app.add_subcommand("status", "Show archive status");
    auto* serve_cmd    = app.add_subcommand("serve", "Start archive HTTP query service");
    auto* daemon_cmd   = app.add_subcommand("daemon", "Long-lived archive query + update service");
    auto* backfill_cmd = app.add_subcommand("backfill", "Fetch native K-lines from TQ");
    auto* derive_cmd   = app.add_subcommand("derive", "Build 10m/3M/12M from archived bars");
    auto* ticks_cmd =
        app.add_subcommand("collect-ticks", "Collect realtime TQ quotes into Parquet");
    auto* query_ticks_cmd = app.add_subcommand("query-ticks", "Query archived tick Parquet shards");
    auto* fetch_many_cmd = app.add_subcommand("fetch-many", "Probe multi-symbol set_chart support");
    auto* fetch_one_cmd  = app.add_subcommand("fetch-one", "Probe one-symbol history page");
    auto* update_cmd =
        app.add_subcommand("update", "Incrementally update latest bars in multi-symbol batches");
    auto* coverage_cmd = app.add_subcommand("coverage", "Show coverage for one archived series");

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
    serve_cmd->add_flag("--collect-ticks", options.serve_collect, "Also collect realtime ticks");
    serve_cmd->add_option("--symbol", options.collect_symbols, "Tick symbol (repeatable)");
    serve_cmd->add_flag("--all", options.all, "Collect all archive universe symbols");
    serve_cmd->add_option("--batch-size", options.batch_size, "Tick flush batch size")
        ->default_val(2000);
    serve_cmd->add_option("--flush-interval-ms", options.flush_interval_ms, "Tick flush interval")
        ->default_val(5000);
    serve_cmd->add_option("--max-ticks", options.max_ticks, "Stop after N ticks (0=unbounded)");
    serve_cmd->add_option("--subscribe-chunk", options.subscribe_chunk, "Subscribe chunk size")
        ->default_val(200);
    daemon_cmd->add_option("--bind", options.bind, "HTTP bind address");
    daemon_cmd->add_option("--port", options.port, "HTTP port")->check(CLI::Range(1, 65535));
    daemon_cmd->add_option("--token", options.token, "Bearer token");
    daemon_cmd->add_flag("--collect-ticks", options.serve_collect, "Also collect realtime ticks");
    daemon_cmd->add_option("--symbol", options.collect_symbols, "Symbol (repeatable)");
    daemon_cmd->add_flag("--all", options.all, "Use all archive universe symbols");
    daemon_cmd->add_flag("--priority", options.priority, "Only cont/index with --all");
    daemon_cmd->add_option("--period", options.period, "Only one native period");
    daemon_cmd->add_option("--skip-period", options.skip_periods, "Native period to skip");
    daemon_cmd->add_option("--batch-symbols", options.batch_symbols, "Symbols per history batch")
        ->default_val(20);
    daemon_cmd
        ->add_option("--update-interval-seconds",
                     options.update_interval_seconds,
                     "Latest K-line update interval; 0 = once/disabled")
        ->default_val(1800);
    daemon_cmd->add_flag("--skip-initial-update",
                         options.skip_initial_update,
                         "Wait one interval before first update");
    daemon_cmd->add_option("--batch-size", options.batch_size, "Tick flush batch size")
        ->default_val(2000);
    daemon_cmd->add_option("--flush-interval-ms", options.flush_interval_ms, "Tick flush interval")
        ->default_val(5000);
    daemon_cmd->add_option("--max-ticks", options.max_ticks, "Stop after N ticks");
    daemon_cmd->add_option("--subscribe-chunk", options.subscribe_chunk, "Tick subscribe chunk")
        ->default_val(200);
    backfill_cmd->add_option("--symbol", options.symbol, "Instrument id (single-series mode)");
    backfill_cmd->add_option("--period", options.period, "Native period, e.g. 1d");
    backfill_cmd->add_flag(
        "--all", options.all, "Backfill all active contracts and native periods");
    backfill_cmd->add_flag(
        "--priority", options.priority, "Only FUTURE_CONT/FUTURE_INDEX when --all");
    backfill_cmd->add_flag("--refresh", options.refresh, "Start from now instead of resuming");
    backfill_cmd->add_option(
        "--max-pages", options.max_pages, "Maximum pages per series (0=unlimited)");
    backfill_cmd->add_option("--max-symbols", options.max_symbols, "Limit symbols in --all mode");
    backfill_cmd
        ->add_option("--limit", options.limit, "Page size hint (TQ archive uses 2000-bar windows)")
        ->default_val(1000);
    backfill_cmd->add_option("--retries", options.retries, "Retries per page")->default_val(3);
    backfill_cmd->add_option("--retry-delay-ms", options.retry_delay_ms, "Initial retry delay")
        ->default_val(5000);
    backfill_cmd->add_option("--workers", options.workers, "Parallel TQ history connections")
        ->default_val(1)
        ->check(CLI::Range(1, 32));
    backfill_cmd->add_option(
        "--skip-period", options.skip_periods, "Native period to skip (repeatable, e.g. 1m)");
    derive_cmd->add_option("--symbol", options.symbol, "Instrument id");
    derive_cmd->add_flag("--all", options.all, "Derive all active contracts");
    derive_cmd->add_flag(
        "--priority", options.priority, "Only FUTURE_CONT/FUTURE_INDEX when --all");
    derive_cmd->add_option("--max-symbols", options.max_symbols, "Limit symbols in --all mode");
    ticks_cmd->add_option("--symbol", options.collect_symbols, "Instrument id (repeatable)");
    ticks_cmd->add_flag("--all", options.all, "Collect all archive universe symbols");
    ticks_cmd->add_option("--batch-size", options.batch_size, "Flush after N ticks")
        ->default_val(2000);
    ticks_cmd->add_option("--flush-interval-ms", options.flush_interval_ms, "Max flush interval")
        ->default_val(5000);
    ticks_cmd->add_option("--max-ticks", options.max_ticks, "Stop after N ticks (0=unbounded)");
    ticks_cmd->add_option("--subscribe-chunk", options.subscribe_chunk, "Subscribe chunk size")
        ->default_val(200);
    query_ticks_cmd->add_option("--symbol", options.symbol, "Instrument id")->required();
    query_ticks_cmd->add_option("--limit", options.limit, "Maximum ticks")->default_val(100);
    fetch_many_cmd->add_option("--symbol", options.collect_symbols, "Instrument id (repeatable)")
        ->required();
    fetch_many_cmd->add_option("--period", options.period, "Native period")->required();
    fetch_many_cmd->add_option("--limit", options.limit, "Page size")->default_val(2000);
    fetch_many_cmd->add_option("--before-ns", options.before_ns, "Exclusive history cursor");
    fetch_one_cmd->add_option("--symbol", options.symbol, "Instrument id")->required();
    fetch_one_cmd->add_option("--period", options.period, "Native period")->required();
    fetch_one_cmd->add_option("--before-ns", options.before_ns, "Exclusive history cursor");
    update_cmd->add_option("--symbol", options.collect_symbols, "Instrument id (repeatable)");
    update_cmd->add_flag("--all", options.all, "Update all archive universe symbols");
    update_cmd->add_flag(
        "--priority", options.priority, "Only FUTURE_CONT/FUTURE_INDEX with --all");
    update_cmd->add_option("--period", options.period, "Only one native period");
    update_cmd->add_option("--max-symbols", options.max_symbols, "Limit symbols");
    update_cmd->add_option("--batch-symbols", options.batch_symbols, "Symbols per set_chart batch")
        ->default_val(20);
    update_cmd->add_option(
        "--skip-period", options.skip_periods, "Native period to skip (repeatable, e.g. 1m)");
    update_cmd->add_option("--retries", options.retries, "Batch retries")->default_val(3);
    update_cmd->add_option("--retry-delay-ms", options.retry_delay_ms, "Initial retry delay")
        ->default_val(5000);
    coverage_cmd->add_option("--symbol", options.symbol, "Instrument id")->required();
    coverage_cmd->add_option("--period", options.period, "Period")->required();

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
        if (app.got_subcommand("daemon")) {
            return command_daemon(options);
        }
        if (app.got_subcommand("backfill")) {
            return command_backfill(options);
        }
        if (app.got_subcommand("derive")) {
            return command_derive(options);
        }
        if (app.got_subcommand("collect-ticks")) {
            return command_collect_ticks(options);
        }
        if (app.got_subcommand("query-ticks")) {
            return command_query_ticks(options);
        }
        if (app.got_subcommand("fetch-many")) {
            return command_fetch_many(options);
        }
        if (app.got_subcommand("fetch-one")) {
            return command_fetch_one(options);
        }
        if (app.got_subcommand("update")) {
            return command_update(options);
        }
        if (app.got_subcommand("coverage")) {
            return command_coverage(options);
        }
    } catch (const std::exception& e) {
        fmt::print(stderr, "{}\n", e.what());
        return 1;
    }

    fmt::print(stderr, "no command selected\n");
    return 2;
}
