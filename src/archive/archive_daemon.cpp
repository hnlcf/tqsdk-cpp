#include "tqsdk/archive/archive_daemon.h"

#include "tqsdk/adapters/tq/tq_md_gateway.h"
#include "tqsdk/archive/archive_db.h"
#include "tqsdk/archive/archive_http_server.h"
#include "tqsdk/archive/archive_jobs.h"
#include "tqsdk/archive/period.h"
#include "tqsdk/archive/symbol_universe.h"
#include "tqsdk/base/constants.h"
#include "tqsdk/base/domain/tick.h"

#include <boost/asio/co_spawn.hpp>
#include <boost/asio/io_context.hpp>
#include <boost/asio/signal_set.hpp>
#include <boost/asio/steady_timer.hpp>
#include <boost/asio/use_awaitable.hpp>
#include <boost/asio/use_future.hpp>

#include <unistd.h>
#include <atomic>
#include <deque>
#include <fstream>
#include <mutex>
#include <thread>

namespace tqsdk::archive {

namespace {

using json = nlohmann::json;

int64_t wall_now_ns() {
    return std::chrono::duration_cast<std::chrono::nanoseconds>(
               std::chrono::system_clock::now().time_since_epoch())
        .count();
}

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

double quote_number(const json& quote, const char* key) {
    auto it = quote.find(key);
    if (it == quote.end() || it->is_null() || !it->is_number()) {
        return kUnknownDouble;
    }
    return it->get<double>();
}

uint64_t quote_unsigned(const json& quote, const char* key) {
    auto it = quote.find(key);
    if (it == quote.end() || it->is_null() || !it->is_number()) {
        return 0;
    }
    return it->get<uint64_t>();
}

Tick tick_from_quote_json(const std::string& symbol, const json& quote) {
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

struct TickSettings {
    int batch_size        = 2000;
    int flush_interval_ms = 5000;
    int max_ticks         = 0;
    int subscribe_chunk   = 200;
};

asio::awaitable<json> collect_ticks_coro(TqMdGateway&             md,
                                         ArchiveDb&               db,
                                         const ArchiveConfig&     cfg,
                                         std::vector<std::string> symbols,
                                         TickSettings             settings,
                                         std::atomic<bool>&       stopping) {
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
        if (event->kind == tqsdk::MarketDataEvent::Kind::Error) {
            SPDLOG_WARN("[archive] tick collector md error: {}", event->error_msg);
            continue;
        }
        if (event->kind != tqsdk::MarketDataEvent::Kind::Diff ||
            !event->payload.contains("quotes") || !event->payload["quotes"].is_object()) {
            continue;
        }
        for (const auto& [symbol, quote] : event->payload["quotes"].items()) {
            if (!quote.is_object()) {
                continue;
            }
            auto tick = tick_from_quote_json(symbol, quote);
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
    co_await md.stop();
    co_return json{{"ok", true},
                   {"symbols", symbols.size()},
                   {"ticks", batch.flushed},
                   {"flushed", batch.flushed}};
}

struct DaemonJob {
    std::string id;
    std::string kind;
    json        params;
    std::string state = "queued";
    json        result;
    std::string error;
    int64_t     created_ns  = 0;
    int64_t     started_ns  = 0;
    int64_t     finished_ns = 0;
};

class JobStore {
public:
    std::string submit(std::string kind, json params) {
        std::lock_guard lock(mutex_);
        auto            job = std::make_shared<DaemonJob>();
        job->id             = fmt::format("job-{}", ++next_id_);
        job->kind           = std::move(kind);
        job->params         = std::move(params);
        job->created_ns     = wall_now_ns();
        jobs_.push_back(job);
        return job->id;
    }

    std::shared_ptr<DaemonJob> take_queued() {
        std::lock_guard lock(mutex_);
        for (auto& job : jobs_) {
            if (job->state == "queued") {
                job->state      = "running";
                job->started_ns = wall_now_ns();
                return job;
            }
        }
        return nullptr;
    }

    void finish(const std::string& id, std::string state, json result, std::string error) {
        std::lock_guard lock(mutex_);
        for (auto& job : jobs_) {
            if (job->id == id) {
                job->state       = std::move(state);
                job->result      = std::move(result);
                job->error       = std::move(error);
                job->finished_ns = wall_now_ns();
                return;
            }
        }
    }

    bool cancel(const std::string& id) {
        std::lock_guard lock(mutex_);
        for (auto& job : jobs_) {
            if (job->id == id) {
                if (job->state == "queued") {
                    job->state       = "cancelled";
                    job->finished_ns = wall_now_ns();
                }
                return true;
            }
        }
        return false;
    }

    json list() const {
        std::lock_guard lock(mutex_);
        json            out = json::array();
        for (const auto& job : jobs_) {
            out.push_back(to_json(*job));
        }
        return out;
    }

    std::optional<json> get(const std::string& id) const {
        std::lock_guard lock(mutex_);
        for (const auto& job : jobs_) {
            if (job->id == id) {
                return to_json(*job);
            }
        }
        return std::nullopt;
    }

private:
    static json to_json(const DaemonJob& job) {
        return json{{"id", job.id},
                    {"kind", job.kind},
                    {"params", job.params},
                    {"state", job.state},
                    {"result", job.result},
                    {"error", job.error},
                    {"created_ns", job.created_ns},
                    {"started_ns", job.started_ns},
                    {"finished_ns", job.finished_ns}};
    }

    mutable std::mutex                      mutex_;
    std::vector<std::shared_ptr<DaemonJob>> jobs_;
    uint64_t                                next_id_ = 0;
};

std::vector<std::string> load_symbols(const ArchiveConfig&        cfg,
                                      const ArchiveDaemonOptions& options,
                                      bool                        all,
                                      bool                        priority,
                                      int                         max_symbols,
                                      const json&                 params) {
    std::vector<std::string> symbols = options.symbols;
    if (params.contains("symbol")) {
        if (params["symbol"].is_string()) {
            symbols.push_back(params["symbol"].get<std::string>());
        } else if (params["symbol"].is_array()) {
            for (const auto& item : params["symbol"]) {
                if (item.is_string()) {
                    symbols.push_back(item.get<std::string>());
                }
            }
        }
    }
    if (all || symbols.empty()) {
        auto universe = load_symbol_universe(cfg.symbols_file);
        if (!universe) {
            throw std::runtime_error(universe.error());
        }
        for (const auto& contract : *universe) {
            if (priority && contract.kind != "FUTURE_CONT" && contract.kind != "FUTURE_INDEX") {
                continue;
            }
            symbols.push_back(contract.symbol);
            if (max_symbols > 0 && symbols.size() >= static_cast<std::size_t>(max_symbols)) {
                break;
            }
        }
    }
    std::vector<std::string> unique;
    unique.reserve(symbols.size());
    for (auto& symbol : symbols) {
        if (std::find(unique.begin(), unique.end(), symbol) == unique.end()) {
            unique.push_back(std::move(symbol));
        }
    }
    return unique;
}

std::vector<UpdatePeriod>
load_periods(const ArchiveDaemonOptions& options, const json& params, bool fallback_all) {
    std::vector<std::string> skip = options.skip_periods;
    if (params.contains("skip_periods") && params["skip_periods"].is_array()) {
        for (const auto& item : params["skip_periods"]) {
            if (item.is_string()) {
                skip.push_back(item.get<std::string>());
            }
        }
    }
    auto skipped = [&](std::string_view id) {
        return std::find(skip.begin(), skip.end(), id) != skip.end();
    };
    std::vector<UpdatePeriod> periods;
    if (params.contains("period") && params["period"].is_string()) {
        const auto id       = params["period"].get<std::string>();
        const auto duration = period_duration(id);
        if (duration == 0) {
            throw std::runtime_error("unknown period " + id);
        }
        if (!skipped(id)) {
            periods.push_back({id, duration});
        }
        return periods;
    }
    if (!fallback_all) {
        return periods;
    }
    for (const auto& period : kArchivePeriods) {
        if (period.native && !skipped(period.id)) {
            periods.push_back({std::string(period.id), period.duration_ns});
        }
    }
    return periods;
}

} // namespace

int run_archive_daemon(const ArchiveConfig& cfg, const ArchiveDaemonOptions& options) {
    ArchiveDb   db(cfg.db);
    std::string error;
    if (!db.open(error) || !db.initialize(error)) {
        std::fprintf(stderr, "archive daemon open failed: %s\n", error.c_str());
        return 1;
    }

    auto              jobs = std::make_shared<JobStore>();
    ArchiveHttpServer server(
        db,
        cfg.bind,
        cfg.port,
        cfg.token,
        cfg.ticks_dir,
        [jobs](std::string_view method,
               std::string_view target,
               std::string_view body) -> std::pair<unsigned, std::string> {
            const auto path_end = target.find('?');
            const auto path     = std::string(target.substr(0, path_end));
            auto       response = [](unsigned status, json value) {
                return std::pair<unsigned, std::string>{status, value.dump()};
            };
            if (method == "GET" && path == "/v1/jobs") {
                return response(200, json{{"ok", true}, {"jobs", jobs->list()}});
            }
            if (method == "POST" && path == "/v1/jobs") {
                try {
                    auto       request = json::parse(std::string(body));
                    const auto kind    = request.value("kind", std::string{});
                    if (kind != "update" && kind != "backfill" && kind != "derive" &&
                        kind != "import") {
                        return response(400, json{{"ok", false}, {"error", "bad job kind"}});
                    }
                    const auto id = jobs->submit(kind, request.value("params", json::object()));
                    return response(202, json{{"ok", true}, {"id", id}});
                } catch (const std::exception& e) {
                    return response(400, json{{"ok", false}, {"error", e.what()}});
                }
            }
            if (path.rfind("/v1/jobs/", 0) == 0) {
                auto       rest  = path.substr(std::string("/v1/jobs/").size());
                const auto slash = rest.find('/');
                const auto id    = rest.substr(0, slash);
                if (slash == std::string::npos && method == "GET") {
                    auto job = jobs->get(id);
                    if (!job) {
                        return response(404, json{{"ok", false}, {"error", "job not found"}});
                    }
                    return response(200, json{{"ok", true}, {"job", *job}});
                }
                if (slash != std::string::npos && rest.substr(slash) == "/cancel" &&
                    method == "POST") {
                    if (!jobs->cancel(id)) {
                        return response(404, json{{"ok", false}, {"error", "job not found"}});
                    }
                    return response(200, json{{"ok", true}});
                }
            }
            return response(404, json{{"ok", false}, {"error", "control endpoint not found"}});
        });
    if (!server.listen(error)) {
        std::fprintf(stderr, "archive daemon listen failed: %s\n", error.c_str());
        return 1;
    }
    std::printf("archive daemon listening on http://%s:%u\n", cfg.bind.c_str(), server.port());
    std::error_code pid_ec;
    if (!cfg.control_pid_file.empty()) {
        std::filesystem::create_directories(cfg.control_pid_file.parent_path(), pid_ec);
        std::ofstream pid_out(cfg.control_pid_file);
        if (pid_out) {
            pid_out << static_cast<long long>(::getpid()) << "\n";
        }
    }
    std::thread server_thread([&] { server.run(); });

    asio::io_context  io;
    auto              tick_md     = std::unique_ptr<TqMdGateway>();
    auto              tick_future = std::future<json>();
    asio::signal_set  signals(io, SIGINT, SIGTERM);
    auto              update_timer = std::make_shared<asio::steady_timer>(io);
    auto              job_timer    = std::make_shared<asio::steady_timer>(io);
    std::atomic<bool> stopping{false};

    std::vector<std::string> symbols;
    try {
        symbols = load_symbols(cfg, options, options.all, options.priority, 0, json::object());
    } catch (const std::exception& e) {
        std::fprintf(stderr, "archive daemon symbols failed: %s\n", e.what());
        server.stop();
        server_thread.join();
        return 1;
    }

    auto stop_task = asio::co_spawn(
        io,
        [&]() -> asio::awaitable<void> {
            co_await signals.async_wait(asio::use_awaitable);
            stopping = true;
            update_timer->cancel();
            job_timer->cancel();
            if (tick_md) {
                co_await tick_md->stop();
            }
        },
        asio::use_future);

    auto update_task = asio::co_spawn(
        io,
        [&]() -> asio::awaitable<void> {
            bool first = true;
            while (!stopping.load()) {
                if (!first || !options.skip_initial_update) {
                    jobs->submit("update",
                                 json{{"all", options.all},
                                      {"priority", options.priority},
                                      {"symbol", symbols},
                                      {"skip_periods", options.skip_periods}});
                }
                first = false;
                if (options.update_interval_seconds <= 0) {
                    break;
                }
                update_timer->expires_after(
                    std::chrono::seconds(std::max(1, options.update_interval_seconds)));
                boost::system::error_code ec;
                co_await update_timer->async_wait(asio::redirect_error(asio::use_awaitable, ec));
                if (ec || stopping.load()) {
                    break;
                }
            }
        },
        asio::use_future);

    auto job_task = asio::co_spawn(
        io,
        [&]() -> asio::awaitable<void> {
            while (!stopping.load()) {
                auto job = jobs->take_queued();
                if (!job) {
                    job_timer->expires_after(std::chrono::milliseconds(100));
                    boost::system::error_code ec;
                    co_await job_timer->async_wait(asio::redirect_error(asio::use_awaitable, ec));
                    continue;
                }
                try {
                    json       result;
                    const auto all         = job->params.value("all", options.all);
                    const auto pri         = job->params.value("priority", options.priority);
                    const auto max_symbols = job->params.value("max_symbols", 0);
                    auto       job_symbols =
                        load_symbols(cfg, options, all, pri, max_symbols, job->params);
                    auto periods = load_periods(options, job->params, true);
                    if (job->kind == "update") {
                        TqHistoryClient client(io.get_executor(), tq_options_from_config(cfg));
                        UpdateOptions   update_options{options.workers * 20, options.workers, 5000};
                        result = co_await update_latest_batches(
                            db, client, update_options, job_symbols, periods, &stopping);
                        co_await client.close();
                    } else if (job->kind == "backfill") {
                        std::vector<BackfillJob> backfill_jobs;
                        for (const auto& symbol : job_symbols) {
                            for (const auto& period : periods) {
                                backfill_jobs.push_back(
                                    BackfillJob{symbol, period.id, period.duration_ns});
                            }
                        }
                        BackfillOptions backfill_options;
                        backfill_options.limit     = job->params.value("limit", 1000);
                        backfill_options.max_pages = job->params.value("max_pages", 0);
                        backfill_options.refresh   = job->params.value("refresh", false);
                        backfill_options.retries   = 3;
                        backfill_options.workers   = job->params.value("workers", options.workers);
                        result                     = co_await run_backfill_jobs(
                            io.get_executor(), db, cfg, backfill_options, backfill_jobs, stopping);
                    } else if (job->kind == "derive") {
                        result = derive_all_series(db, job_symbols);
                    } else if (job->kind == "import") {
                        const auto symbol   = job->params.value("symbol", std::string{});
                        const auto period   = job->params.value("period", std::string{});
                        const auto file     = job->params.value("file", std::string{});
                        const auto source   = job->params.value("source", std::string{"imported"});
                        const auto duration = period_duration(period);
                        if (symbol.empty() || duration == 0 || file.empty()) {
                            throw std::runtime_error("import requires symbol, period and file");
                        }
                        std::ifstream in(file);
                        if (!in) {
                            throw std::runtime_error("cannot open " + file);
                        }
                        json root;
                        in >> root;
                        const json* array = &root;
                        if (root.is_object() && root.contains("bars")) {
                            array = &root["bars"];
                        }
                        if (!array->is_array()) {
                            throw std::runtime_error("bars must be an array or {bars:[...]}");
                        }
                        std::vector<KlineBar> bars;
                        bars.reserve(array->size());
                        for (const auto& item : *array) {
                            bars.push_back(item.get<KlineBar>());
                        }
                        std::sort(bars.begin(), bars.end(), [](const auto& a, const auto& b) {
                            return a.datetime < b.datetime;
                        });
                        std::string write_error;
                        if (!db.upsert_bars(symbol, duration, bars, source, write_error)) {
                            throw std::runtime_error(write_error);
                        }
                        ArchiveSeriesState state;
                        state.symbol      = symbol;
                        state.duration_ns = duration;
                        state.earliest_ns = bars.empty() ? 0 : bars.front().datetime;
                        state.latest_ns   = bars.empty() ? 0 : bars.back().datetime;
                        state.status      = "ok";
                        state.last_run_ns = wall_now_ns();
                        if (!db.upsert_state(state, write_error)) {
                            throw std::runtime_error(write_error);
                        }
                        result = json{{"ok", true},
                                      {"symbol", symbol},
                                      {"duration_ns", duration},
                                      {"bars", bars.size()},
                                      {"source", source}};
                    }
                    jobs->finish(job->id, "succeeded", std::move(result), "");
                } catch (const std::exception& e) {
                    jobs->finish(job->id, "failed", json::object(), e.what());
                }
            }
        },
        asio::use_future);

    TickSettings tick_settings;
    tick_settings.batch_size        = options.tick_batch_size;
    tick_settings.flush_interval_ms = options.tick_flush_interval_ms;
    tick_settings.max_ticks         = options.tick_max_ticks;
    tick_settings.subscribe_chunk   = options.tick_subscribe_chunk;
    if (options.collect_ticks) {
        tick_md = std::make_unique<TqMdGateway>(
            io.get_executor(), cfg.tq_host, cfg.tq_port, cfg.tq_path, cfg.tq_ca_file);
        tick_future = asio::co_spawn(
            io,
            [&, tick_settings]() -> asio::awaitable<json> {
                co_return co_await collect_ticks_coro(
                    *tick_md, db, cfg, symbols, tick_settings, stopping);
            },
            asio::use_future);
    }

    io.run();
    stopping = true;
    update_timer->cancel();
    job_timer->cancel();
    signals.cancel();
    server.stop();
    server_thread.join();
    std::string failure;
    try {
        stop_task.wait();
        update_task.wait();
        job_task.wait();
        if (tick_future.valid()) {
            tick_future.wait();
        }
    } catch (const std::exception& e) {
        failure = e.what();
    }
    if (!cfg.control_pid_file.empty()) {
        std::error_code ec;
        std::filesystem::remove(cfg.control_pid_file, ec);
    }
    if (!failure.empty()) {
        std::fprintf(stderr, "archive daemon failed: %s\n", failure.c_str());
        return 1;
    }
    return 0;
}

} // namespace tqsdk::archive
