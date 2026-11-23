#include "tqsdk/archive/archive_daemon.h"

#include "tqsdk/adapters/tq/tq_md_gateway.h"
#include "tqsdk/archive/archive_db.h"
#include "tqsdk/archive/archive_http_server.h"
#include "tqsdk/archive/archive_jobs.h"

#include "tqsdk/archive/period.h"
#include "tqsdk/archive/symbol_universe.h"
#include "tqsdk/base/constants.h"
#include "tqsdk/base/domain/tick.h"
#include "archive_job_store.h"
#include "archive_tick_service.h"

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

using detail::collect_ticks_coro;
using detail::JobStore;
using detail::TickRuntime;
using detail::TickSettings;

using json = nlohmann::json;

int64_t wall_now_ns() {
    return std::chrono::duration_cast<std::chrono::nanoseconds>(
               std::chrono::system_clock::now().time_since_epoch())
        .count();
}

std::vector<std::string> load_symbols(
    const ArchiveConfig& cfg, bool all, bool priority, int max_symbols, const json& params) {
    std::vector<std::string> symbols       = cfg.universe.symbols;
    const auto*              symbol_params = params.contains("symbols")  ? &params["symbols"]
                                             : params.contains("symbol") ? &params["symbol"]
                                                                         : nullptr;
    if (symbol_params != nullptr) {
        std::vector<std::string> requested;
        if (symbol_params->is_string()) {
            requested.push_back(symbol_params->get<std::string>());
        } else if (symbol_params->is_array()) {
            for (const auto& item : *symbol_params) {
                if (item.is_string()) {
                    requested.push_back(item.get<std::string>());
                }
            }
        }
        if (!requested.empty()) {
            symbols = std::move(requested);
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
load_periods(const ArchiveConfig& cfg, const json& params, bool fallback_all) {
    std::vector<std::string> skip = cfg.universe.skip_periods;
    if (params.contains("skip_periods") && params["skip_periods"].is_array()) {
        skip.clear();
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
    if (params.contains("periods") && params["periods"].is_array()) {
        for (const auto& item : params["periods"]) {
            if (!item.is_string()) {
                continue;
            }
            const auto id       = item.get<std::string>();
            const auto duration = period_duration(id);
            if (duration != 0 && !skipped(id)) {
                periods.push_back({id, duration});
            }
        }
        return periods;
    }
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

int run_archive_daemon(const ArchiveConfig& cfg) {
    ArchiveDb   db(cfg.db);
    std::string error;
    if (!db.open(error) || !db.initialize(error)) {
        std::fprintf(stderr, "archive daemon open failed: %s\n", error.c_str());
        return 1;
    }

    auto jobs     = std::make_shared<JobStore>();
    auto tick     = std::make_shared<TickRuntime>();
    tick->desired = cfg.tick.enabled;
    ArchiveHttpServer server(
        db,
        cfg.bind,
        cfg.port,
        cfg.token,
        cfg.ticks_dir,
        [jobs, tick](std::string_view method,
                     std::string_view target,
                     std::string_view body) -> std::pair<unsigned, std::string> {
            const auto path_end = target.find('?');
            const auto path     = std::string(target.substr(0, path_end));
            auto       response = [](unsigned status, json value) {
                return std::pair<unsigned, std::string>{status, value.dump()};
            };
            if (method == "GET" && path == "/v1/services") {
                return response(200, json{{"ok", true}, {"tick", tick->status()}});
            }
            if (path == "/v1/services/tick" && method == "GET") {
                return response(200, json{{"ok", true}, {"tick", tick->status()}});
            }
            if (path == "/v1/services/tick/start" && method == "POST") {
                tick->desired = true;
                return response(202, json{{"ok", true}, {"tick", tick->status()}});
            }
            if (path == "/v1/services/tick/stop" && method == "POST") {
                tick->desired = false;
                return response(202, json{{"ok", true}, {"tick", tick->status()}});
            }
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
                    const auto id = jobs->submit(kind,
                                                 request.value("params", json::object()),
                                                 request.value("priority", 0));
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
    asio::signal_set  signals(io, SIGINT, SIGTERM);
    auto              update_timer = std::make_shared<asio::steady_timer>(io);
    auto              job_timer    = std::make_shared<asio::steady_timer>(io);
    auto              tick_timer   = std::make_shared<asio::steady_timer>(io);
    std::atomic<bool> stopping{false};

    std::vector<std::string> symbols;
    try {
        symbols = load_symbols(cfg, cfg.universe.all, cfg.universe.priority, 0, json::object());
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
            stopping      = true;
            tick->desired = false;
            tick->cancel  = true;
            update_timer->cancel();
            job_timer->cancel();
            tick_timer->cancel();
        },
        asio::use_future);

    auto update_task = asio::co_spawn(
        io,
        [&]() -> asio::awaitable<void> {
            bool first = true;
            while (!stopping.load()) {
                if (!first || cfg.daemon.initial_update) {
                    try {
                        jobs->submit("update",
                                     json{{"all", cfg.universe.all},
                                          {"priority", cfg.universe.priority},
                                          {"symbol", symbols},
                                          {"skip_periods", cfg.universe.skip_periods}},
                                     100);
                    } catch (const std::exception& e) {
                        SPDLOG_WARN("[archive] update scheduler skipped: {}", e.what());
                    }
                }
                first = false;
                if (cfg.daemon.update_interval_seconds <= 0) {
                    break;
                }
                update_timer->expires_after(
                    std::chrono::seconds(std::max(1, cfg.daemon.update_interval_seconds)));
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
                    const auto all         = job->params.value("all", cfg.universe.all);
                    const auto pri         = job->params.value("priority", cfg.universe.priority);
                    const auto max_symbols = job->params.value("max_symbols", 0);
                    auto       job_symbols = load_symbols(cfg, all, pri, max_symbols, job->params);
                    auto       periods     = load_periods(cfg, job->params, true);
                    if (job->kind == "update") {
                        TqHistoryClient client(io.get_executor(), tq_options_from_config(cfg));
                        UpdateOptions   update_options{
                            cfg.daemon.default_workers * 20, cfg.daemon.default_workers, 5000};
                        result = co_await update_latest_batches(
                            db, client, update_options, job_symbols, periods, &job->cancel);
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
                        backfill_options.workers =
                            job->params.value("workers", cfg.daemon.default_workers);
                        result = co_await run_backfill_jobs(io.get_executor(),
                                                            db,
                                                            cfg,
                                                            backfill_options,
                                                            backfill_jobs,
                                                            job->cancel);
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
                    jobs->finish(job->id,
                                 job->cancel.load() ? "cancelled" : "succeeded",
                                 std::move(result),
                                 "");
                } catch (const std::exception& e) {
                    jobs->finish(job->id, "failed", json::object(), e.what());
                }
            }
        },
        asio::use_future);

    TickSettings tick_settings;
    tick_settings.batch_size        = cfg.tick.batch_size;
    tick_settings.flush_interval_ms = cfg.tick.flush_interval_ms;
    tick_settings.subscribe_chunk   = cfg.tick.subscribe_chunk;
    auto tick_task                  = asio::co_spawn(
        io,
        [&, tick_settings]() -> asio::awaitable<void> {
            while (!stopping.load()) {
                if (tick->desired.load() && !tick->running.load()) {
                    tick->cancel  = false;
                    tick->running = true;
                    tick->md      = std::make_unique<TqMdGateway>(
                        io.get_executor(), cfg.tq_host, cfg.tq_port, cfg.tq_path, cfg.tq_ca_file);
                    {
                        std::lock_guard lock(tick->mutex);
                        tick->started_ns = wall_now_ns();
                        tick->last_error.clear();
                    }
                    tick->future = asio::co_spawn(
                        io,
                        [&, tick_settings]() -> asio::awaitable<json> {
                            co_return co_await collect_ticks_coro(
                                *tick->md, db, cfg, symbols, tick_settings, tick->cancel);
                        },
                        asio::use_future);
                }
                if (!tick->desired.load() && tick->running.load() && tick->md) {
                    tick->cancel = true;
                    co_await tick->md->stop();
                }
                if (tick->future.valid() &&
                    tick->future.wait_for(std::chrono::seconds(0)) == std::future_status::ready) {
                    try {
                        tick->future.get();
                    } catch (const std::exception& e) {
                        {
                            std::lock_guard lock(tick->mutex);
                            tick->last_error = e.what();
                        }
                        // 连接失败时不要每 200ms 重连 TQ；由操作者或下次
                        // service start 重新触发。
                        tick->desired = false;
                    }
                    tick->running = false;
                    tick->md.reset();
                }
                tick_timer->expires_after(std::chrono::milliseconds(200));
                boost::system::error_code ec;
                co_await tick_timer->async_wait(asio::redirect_error(asio::use_awaitable, ec));
            }
            tick->desired = false;
            tick->cancel  = true;
            if (tick->md) {
                co_await tick->md->stop();
            }
            while (tick->future.valid() &&
                   tick->future.wait_for(std::chrono::seconds(0)) != std::future_status::ready) {
                tick_timer->expires_after(std::chrono::milliseconds(50));
                boost::system::error_code ec;
                co_await tick_timer->async_wait(asio::redirect_error(asio::use_awaitable, ec));
            }
            if (tick->future.valid()) {
                try {
                    tick->future.get();
                } catch (const std::exception& e) {
                    std::lock_guard lock(tick->mutex);
                    tick->last_error = e.what();
                }
            }
            tick->running = false;
            tick->md.reset();
        },
        asio::use_future);

    io.run();
    stopping = true;
    update_timer->cancel();
    job_timer->cancel();
    tick_timer->cancel();
    signals.cancel();
    server.stop();
    server_thread.join();
    std::string failure;
    try {
        stop_task.wait();
        update_task.wait();
        job_task.wait();
        tick_task.wait();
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
