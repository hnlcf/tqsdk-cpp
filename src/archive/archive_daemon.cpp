#include "tqsdk/archive/archive_daemon.h"

#include "tqsdk/adapters/tq/tq_md_gateway.h"
#include "tqsdk/archive/archive_db.h"
#include "tqsdk/archive/archive_http_server.h"
#include "tqsdk/archive/archive_jobs.h"

#include "tqsdk/archive/period.h"
#include "tqsdk/archive/symbol_universe.h"
#include "tqsdk/base/constants.h"
#include "tqsdk/base/domain/tick.h"
#include "archive_job_runner.h"
#include "archive_job_store.h"
#include "archive_service_registry.h"
#include "archive_tick_service.h"
#include "archive_tick_socket.h"
#include "archive_tick_writer.h"
#include "archive_update_scheduler.h"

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

using detail::ArchiveTickService;
using detail::ArchiveTickSocketServer;
using detail::ArchiveTickWriter;
using detail::collect_ticks_coro;
using detail::JobRunner;
using detail::JobStore;
using detail::ServiceRegistry;
using detail::TickRuntime;
using detail::TickSettings;
using detail::UpdateScheduler;

using json = nlohmann::json;

int64_t wall_now_ns() {
    return std::chrono::duration_cast<std::chrono::nanoseconds>(
               std::chrono::system_clock::now().time_since_epoch())
        .count();
}

} // namespace

int run_archive_daemon(const ArchiveConfig& cfg) {
    ArchiveDb   db(cfg.db);
    std::string error;
    if (!db.open(error) || !db.initialize(error)) {
        std::fprintf(stderr, "archive daemon open failed: %s\n", error.c_str());
        return 1;
    }

    auto jobs = std::make_shared<JobStore>(cfg.daemon.max_queued_jobs, cfg.jobs_db);
    if (cfg.daemon.job_retention_days > 0) {
        jobs->prune_finished(static_cast<int64_t>(cfg.daemon.job_retention_days) * 86400LL *
                             1000000000LL);
    }
    auto tick        = std::make_shared<TickRuntime>();
    tick->desired    = cfg.tick.enabled;
    auto tick_writer = std::make_unique<ArchiveTickWriter>(
        db, cfg.ticks_dir, cfg.tick.writer_flush_ms, cfg.tick.rotation_bytes);
    tick_writer->start();
    auto services = std::make_shared<ServiceRegistry>();
    services->register_service("tick", [tick] { return tick->status(); });
    services->register_service("tick_ingest",
                               [writer = tick_writer.get()] { return writer->metrics(); });
    services->register_service("jobs", [jobs] { return jobs->summary(); });
    services->register_service("query", [&cfg] {
        return json{{"kind", "query_http"}, {"bind", cfg.bind}, {"port", cfg.port}};
    });
    ArchiveHttpServer server(
        db,
        cfg.bind,
        cfg.port,
        cfg.token,
        cfg.ticks_dir,
        [jobs, tick, writer = tick_writer.get(), services](
            std::string_view method,
            std::string_view target,
            std::string_view body) -> std::pair<unsigned, std::string> {
            const auto path_end = target.find('?');
            const auto path     = std::string(target.substr(0, path_end));
            auto       response = [](unsigned status, json value) {
                return std::pair<unsigned, std::string>{status, value.dump()};
            };
            if (method == "GET" && path == "/v1/services") {
                return response(200,
                                json{{"ok", true},
                                     {"tick", tick->status()},
                                     {"services", services->snapshot()}});
            }
            if (path == "/v1/services/tick" && method == "GET") {
                return response(200, json{{"ok", true}, {"tick", tick->status()}});
            }
            if (method == "GET" && path.rfind("/v1/services/", 0) == 0) {
                const auto name = path.substr(std::string("/v1/services/").size());
                if (auto value = services->get(name); value.has_value()) {
                    return response(200, json{{"ok", true}, {"service", name}, {"status", *value}});
                }
                return response(404, json{{"ok", false}, {"error", "service not found"}});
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
                        kind != "import" && kind != "compact_ticks") {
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
        },
        {},
        false);
    if (!server.listen(error)) {
        std::fprintf(stderr, "archive daemon listen failed: %s\n", error.c_str());
        return 1;
    }
    std::printf("archive daemon listening on http://%s:%u\n", cfg.bind.c_str(), server.port());

    std::unique_ptr<ArchiveHttpServer> ingest_server;
    std::thread                        ingest_thread;
    if (cfg.ingest_enabled && cfg.ingest_port != cfg.port) {
        const auto ingest_token = cfg.ingest_token.empty() ? cfg.token : cfg.ingest_token;
        ingest_server           = std::make_unique<ArchiveHttpServer>(
            db,
            cfg.ingest_bind,
            cfg.ingest_port,
            ingest_token,
            cfg.ticks_dir,
            ArchiveHttpServer::ControlHandler{},
            std::vector<std::string>{"/v1/ticks/ingest", "/healthz", "/v1/status"},
            true);
        ingest_server->set_tick_writer(tick_writer.get());
        if (!ingest_server->listen(error)) {
            std::fprintf(stderr, "archive ingest listen failed: %s\n", error.c_str());
            tick_writer->stop();
            server.stop();
            return 1;
        }
        std::printf("archive tick ingest listening on http://%s:%u\n",
                    cfg.ingest_bind.c_str(),
                    ingest_server->port());
        ingest_thread = std::thread([&] { ingest_server->run(); });
    }

    std::unique_ptr<ArchiveTickSocketServer> tick_socket;
    std::thread                              tick_socket_thread;
    if (cfg.tick_socket_enabled && !cfg.tick_socket.empty()) {
        tick_socket = std::make_unique<ArchiveTickSocketServer>(cfg.tick_socket, *tick_writer);
        if (!tick_socket->listen(error)) {
            std::fprintf(stderr, "archive tick socket listen failed: %s\n", error.c_str());
            tick_socket.reset();
        } else {
            std::printf("archive tick ingest UDS %s\n", cfg.tick_socket.c_str());
            tick_socket_thread = std::thread([&] { tick_socket->run(); });
        }
    }

    std::error_code pid_ec;
    if (!cfg.control_pid_file.empty()) {
        std::filesystem::create_directories(cfg.control_pid_file.parent_path(), pid_ec);
        std::ofstream pid_out(cfg.control_pid_file);
        if (pid_out) {
            pid_out << static_cast<long long>(::getpid()) << "\n";
        }
    }
    std::thread server_thread([&] { server.run(); });

    asio::io_context                    io;
    asio::signal_set                    signals(io, SIGINT, SIGTERM);
    JobRunner                           job_runner(io, db, cfg, jobs, tick_writer.get());
    std::shared_ptr<UpdateScheduler>    scheduler;
    std::unique_ptr<ArchiveTickService> tick_service;
    std::atomic<bool>                   stopping{false};

    std::vector<std::string> symbols;
    try {
        symbols = JobRunner::load_symbols(
            cfg, cfg.universe.all, cfg.universe.priority, 0, json::object());
    } catch (const std::exception& e) {
        std::fprintf(stderr, "archive daemon symbols failed: %s\n", e.what());
        server.stop();
        ingest_server.reset();
        tick_writer->stop();
        server_thread.join();
        return 1;
    }

    scheduler    = std::make_shared<UpdateScheduler>(io, cfg, symbols, jobs);
    tick_service = std::make_unique<ArchiveTickService>(io, cfg, symbols, tick);
    services->register_service("update_scheduler", [scheduler] { return scheduler->status(); });
    services->register_service("job_runner", [&job_runner] { return job_runner.status(); });

    auto stop_task = asio::co_spawn(
        io,
        [&]() -> asio::awaitable<void> {
            co_await signals.async_wait(asio::use_awaitable);
            stopping      = true;
            tick->desired = false;
            tick_service->request_stop();
            scheduler->stop();
            job_runner.stop();
        },
        asio::use_future);

    auto update_task = asio::co_spawn(io, scheduler->run(stopping), asio::use_future);

    auto job_task = asio::co_spawn(io, job_runner.run(stopping), asio::use_future);

    auto tick_task = asio::co_spawn(io, tick_service->run(db, stopping), asio::use_future);

    io.run();
    stopping = true;
    tick_service->request_stop();
    scheduler->stop();
    job_runner.stop();
    signals.cancel();
    server.stop();
    if (ingest_server) {
        ingest_server->stop();
    }
    if (tick_socket) {
        tick_socket->stop();
    }
    server_thread.join();
    if (ingest_thread.joinable()) {
        ingest_thread.join();
    }
    if (tick_socket_thread.joinable()) {
        tick_socket_thread.join();
    }
    tick_writer->stop();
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
