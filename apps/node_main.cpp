#include "tqsdk/base/pch.h"

#include "tqsdk/base/trading/holiday_calendar.h"
#include "tqsdk/base/util/log.h"
#include "tqsdk/base/util/spawn_logged.h"
#include "tqsdk/config/parse.h"
#include "tqsdk/node/api/tqapi.h"
#include "tqsdk/node/config/node_engine_factory.h"
#include "tqsdk/node/data/archive_tick_sink.h"
#include "tqsdk/node/data/tick_store.h"
#include "tqsdk/node/instrument/instrument_catalog.h"
#include "tqsdk/node/multiaccount/multi_account_manager.h"
#include "tqsdk/node/serve/http_server.h"

#include <boost/asio/signal_set.hpp>
#include <CLI/CLI.hpp>

// ============================================================================
// tqsdk-node —— 数据服务进程
// ----------------------------------------------------------------------------
// 职责：
//   1. 以 IpcRole::Node 连接 gw 端点，拉取行情/交易并合并为进程内权威截面
//      （TqApi + RemoteMdGateway/RemoteTdGateway，md_loop/td_loop 完成合并）。
//   2. 通过 serve 层（HttpServer）对外暴露 REST：行情/账户/订单/持仓 + 下单/撤单。
//
// 用法：
//   tqsdk-node -c config          # config 目录，自动读取 node.toml + [include]
//   tqsdk-node -c config/node.toml # 也兼容单文件入口
//
// 数据流：
//   gw --IPC(MarketDataPush/TradePush)--> RemoteMd/TdGateway::output()
//        -> TqApi.md_loop/td_loop -> DiffMergeEngine -> DataManager
//        -> HttpServer 读 DataManager -> HTTP JSON 响应
//   HTTP POST/DELETE /order -> TqApi.insert_order/cancel_order -> RemoteTdGateway
//        -> IPC Command -> gw -> 真实网关
// ============================================================================

namespace {

using namespace tqsdk;

// 持有运行期全部对象，保证生命周期覆盖 io.run()。
struct NodeRuntime {
    std::shared_ptr<auth::RemoteAuthService>   remote_auth;
    std::shared_ptr<ipc::RemoteMetricsService> remote_metrics;
    std::shared_ptr<InstrumentCatalog>         catalog;
    std::shared_ptr<KlineStore>                kline_store;
    std::shared_ptr<TickStore>                 tick_store;
    std::shared_ptr<ArchiveTickSink>           archive_tick_sink;
    std::shared_ptr<audit::Log>                audit;
    std::shared_ptr<ContinuousTable>           continuous;
    std::shared_ptr<TqApi>                     api;
    std::shared_ptr<MultiAccountManager>       accounts;
    std::unique_ptr<serve::HttpServer>         http;
};

} // namespace

int main(int argc, char** argv) {
    CLI::App    app{"tqsdk-node: data service process (gw proxy + HTTP serve)"};
    std::string config_path;
    std::string log_level;
    int         threads      = 0;
    bool        check_config = false;
    app.add_flag(
        "--check-config", check_config, "Validate config and exit without starting services");
    app.add_option("-c,--config", config_path, "Path to node config TOML or config directory")
        ->required();
    app.add_option("-l,--log-level", log_level, "Log level (overrides TQSDK_LOG_LEVEL)");
    app.add_option("-t,--threads", threads, "IO worker threads (overrides [runtime].threads)");
    app.set_version_flag("-v,--version",
                         fmt::format("{} {}", tqsdk::kPackageName, tqsdk::kVersion));
    CLI11_PARSE(app, argc, argv);

    tqsdk::setup_logging(tqsdk::LogOptions{log_level});

    auto cfg_result = load_node_config(config_path);
    if (!cfg_result) {
        SPDLOG_CRITICAL("failed to load config '{}': {} ({})",
                        config_path,
                        cfg_result.error().detail,
                        config::config_error_name(cfg_result.error().code));
        return 1;
    }
    NodeConfig cfg = std::move(*cfg_result);

    if (threads > 0) {
        cfg.runtime.threads = normalize_worker_threads(threads);
    }
    if (check_config) {
        SPDLOG_INFO("[node] config ok: {}", config_path);
        return 0;
    }

    // Start the holiday refresher only after CLI parsing/config loading.
    // Otherwise `--help`/`--version` create a background network thread and
    // then return from main while that thread is still touching process-wide
    // objects, which produced a SIGSEGV during static teardown.
    tqsdk::HolidayCalendar::start_global();

    if (cfg.serve.auth.enabled) {
        if (cfg.serve.auth.token.empty() && !cfg.serve.auth.token_env.empty()) {
            if (const char* env = std::getenv(cfg.serve.auth.token_env.c_str()); env != nullptr) {
                cfg.serve.auth.token = env;
            }
        }
        if (cfg.serve.auth.token.empty()) {
            SPDLOG_CRITICAL("[node] serve auth enabled but no token/token_env is configured");
            return 1;
        }
    }

    asio::io_context io;
    auto             io_ex   = io.get_executor();
    auto             core_ex = asio::make_strand(io);
    auto             rt      = std::make_shared<NodeRuntime>();

    if (cfg.cache.kline.enabled) {
        rt->kline_store = std::make_shared<KlineStore>(cfg.cache.kline);
        if (!rt->kline_store->ready()) {
            SPDLOG_WARN("[node] kline cache unavailable; continuing without history cache");
        }
    }
    if (cfg.cache.continuous.enabled) {
        rt->continuous = std::make_shared<ContinuousTable>(cfg.cache.continuous);
        if (!rt->continuous->load_local()) {
            SPDLOG_WARN("[node] continuous table not available yet; background refresh will retry");
        }
        rt->continuous->start_background_refresh();
    }
    if (cfg.audit.enabled) {
        try {
            rt->audit = std::make_shared<audit::Log>(cfg.audit);
        } catch (const std::exception& e) {
            SPDLOG_CRITICAL("[node] failed to open audit log '{}': {}", cfg.audit.file, e.what());
            return 1;
        }
    }
    if (cfg.cache.tick.enabled) {
        rt->tick_store = std::make_shared<TickStore>(cfg.cache.tick);
        if (!rt->tick_store->ready()) {
            SPDLOG_WARN("[node] tick cache unavailable; continuing without tick persistence");
        }
    }

    // 引导协程：建连 gw -> 建 TqApi -> 预订阅 -> 起 HTTP serve。
    // 失败（gw 未就绪/握手失败）记错误并停止 io。
    // TqApi/网关/DataManager 全部绑定 core_ex；HTTP 连接 I/O 在 io_ex 的
    // 每连接 strand 上并行，进入路由 handler 前切回 core_ex。
    auto bootstrap = [&io, io_ex, core_ex, rt, &cfg]() -> asio::awaitable<void> {
        if (cfg.accounts.empty()) {
            SPDLOG_CRITICAL("[node] no IPC gateway accounts configured");
            io.stop();
            co_return;
        }
        auto primary_it =
            std::find_if(cfg.accounts.begin(), cfg.accounts.end(), [&](const auto& account) {
                return cfg.primary_account.empty() || account.id == cfg.primary_account;
            });
        if (primary_it == cfg.accounts.end()) {
            SPDLOG_CRITICAL("[node] primary account '{}' not found", cfg.primary_account);
            io.stop();
            co_return;
        }

        auto primary_cfg = make_remote_engine_config(primary_it->ipc, primary_it->id);
        primary_cfg.md.archive.endpoint = cfg.history.endpoint;
        primary_cfg.md.archive.token    = cfg.history.token;
        primary_cfg.md.archive_first    = cfg.history.archive_first;
        primary_cfg.md.tq_fallback      = cfg.history.tq_fallback;
        auto runtime_result =
            co_await make_engine_runtime(io, primary_cfg, core_ex, rt->kline_store);
        if (!runtime_result) {
            SPDLOG_CRITICAL("[node] failed to connect/init upstream gw: {} ({})",
                            runtime_result.error().detail,
                            gateway::gateway_error_name(runtime_result.error().code));
            io.stop();
            co_return;
        }
        auto primary       = std::shared_ptr<TqApi>(std::move(runtime_result->api));
        rt->api            = primary;
        rt->remote_auth    = std::move(runtime_result->auth);
        rt->remote_metrics = std::move(runtime_result->metrics);

        // auth 属于 gw；node 只取快照。只有确实需要下载目录时才单独申请
        // catalog token，避免把 token 暴露给不需要它的 node。
        if (rt->remote_auth) {
            rt->remote_auth->set_catalog_token_enabled(cfg.cache.instruments.enabled &&
                                                       !cfg.cache.instruments.url.empty());
            const auto auth_refresh = co_await rt->remote_auth->refresh();
            if (!auth_refresh) {
                SPDLOG_WARN("[node] auth service snapshot failed: {} ({})",
                            auth_refresh.error().detail,
                            ipc::ipc_error_name(auth_refresh.error().code));
            } else {
                const auto snap = rt->remote_auth->snapshot();
                SPDLOG_INFO("[node] auth snapshot: enabled={} logged_in={} user={}",
                            snap.enabled,
                            snap.logged_in,
                            snap.user_name);
            }
            rt->remote_auth->start();
        }
        if (rt->remote_metrics) {
            rt->remote_metrics->start();
        }
        if (cfg.cache.instruments.enabled) {
            rt->catalog =
                std::make_shared<InstrumentCatalog>(cfg.cache.instruments, rt->remote_auth);
            if (!rt->catalog->load_local()) {
                SPDLOG_WARN(
                    "[node] instrument catalog not available yet; background refresh will retry");
            }
            rt->catalog->start_background_refresh();
        }
        rt->accounts                 = std::make_shared<MultiAccountManager>();
        const std::string primary_id = primary_it->id;
        if (!rt->accounts->add_account(primary_id, primary)) {
            SPDLOG_CRITICAL("[node] invalid/duplicate primary account id: {}", primary_id);
            io.stop();
            co_return;
        }
        SPDLOG_INFO("[node] upstream gateway ready (account={})", primary_id);
        if (rt->tick_store) {
            auto store = rt->tick_store;
            primary->set_tick_sink([store](const Tick& tick) { store->append(tick); });
        }
        if (cfg.tick_sink.enabled && !cfg.tick_sink.endpoint.empty()) {
            ArchiveTickSink::Options sink_options;
            sink_options.endpoint          = cfg.tick_sink.endpoint;
            sink_options.token             = cfg.tick_sink.token;
            sink_options.batch_size        = cfg.tick_sink.batch_size;
            sink_options.flush_interval_ms = cfg.tick_sink.flush_interval_ms;
            sink_options.max_queue         = cfg.tick_sink.max_queue;
            rt->archive_tick_sink          = std::make_shared<ArchiveTickSink>(sink_options);
            auto sink                      = rt->archive_tick_sink;
            primary->add_tick_sink([sink](const Tick& tick) { sink->on_tick(tick); });
            primary->add_close_hook([sink] { sink->stop(); });
            SPDLOG_INFO("[node] archive tick sink enabled -> {} batch={} flush={}ms",
                        cfg.tick_sink.endpoint,
                        cfg.tick_sink.batch_size,
                        cfg.tick_sink.flush_interval_ms);
        }

        // 预订阅：让服务启动后即持续有数据，便于 curl 直接读到。
        for (const auto& sym : cfg.serve.symbols) {
            primary->get_quote(sym); // 触发订阅（不存在则创建占位并订阅）
            // tick sink 只对已创建的 TickSeries 生效；开启持久化时预创建窗口。
            if (rt->tick_store) {
                primary->get_tick_serial(sym, 200);
            }
            SPDLOG_INFO("[node] pre-subscribed quote {}", sym);
        }

        // 额外账户：每个账户通过自己的 IPC 组连接一个 gw，使用独立 TqApi/DataManager。
        for (const auto& account : cfg.accounts) {
            if (account.id == primary_id || rt->accounts->find_account(account.id)) {
                continue;
            }
            auto account_cfg                = make_remote_engine_config(account.ipc, account.id);
            account_cfg.md.archive.endpoint = cfg.history.endpoint;
            account_cfg.md.archive.token    = cfg.history.token;
            account_cfg.md.archive_first    = cfg.history.archive_first;
            account_cfg.md.tq_fallback      = cfg.history.tq_fallback;
            auto extra_result = co_await try_make_tqapi(io, account_cfg, core_ex, nullptr);
            if (!extra_result) {
                SPDLOG_ERROR("[node] account {} failed to connect: {} ({})",
                             account.id,
                             extra_result.error().detail,
                             gateway::gateway_error_name(extra_result.error().code));
                continue;
            }
            auto extra = std::shared_ptr<TqApi>(std::move(*extra_result));
            rt->accounts->add_account(account.id, extra);
            if (rt->archive_tick_sink) {
                auto sink = rt->archive_tick_sink;
                extra->add_tick_sink([sink](const Tick& tick) { sink->on_tick(tick); });
            }
            for (const auto& sym : cfg.serve.symbols) {
                extra->get_quote(sym);
            }
            if (account.ipc.transport == IpcTransport::Tcp) {
                SPDLOG_INFO("[node] account {} connected to gw {}:{}",
                            account.id,
                            account.ipc.tcp_host,
                            account.ipc.tcp_port);
            } else {
                SPDLOG_INFO(
                    "[node] account {} connected to gw UDS {}", account.id, account.ipc.socket);
            }
        }

        serve::WsOptions ws_opts;
        ws_opts.path               = cfg.serve.ws.path;
        ws_opts.heartbeat_interval = cfg.serve.ws.heartbeat_interval;
        ws_opts.max_clients        = cfg.serve.ws.max_clients;
        ws_opts.max_queue          = cfg.serve.ws.max_queue;
        ws_opts.coalesce           = cfg.serve.ws.coalesce;
        ws_opts.binary             = cfg.serve.ws.binary;

        serve::AuthOptions auth_opts;
        auth_opts.enabled           = cfg.serve.auth.enabled;
        auth_opts.token             = cfg.serve.auth.token;
        auth_opts.allow_query_token = cfg.serve.auth.allow_query_token;
        auth_opts.exempt_healthz    = cfg.serve.auth.exempt_healthz;
        auth_opts.allowed_origins   = cfg.serve.auth.allowed_origins;
        rt->http                    = std::make_unique<serve::HttpServer>(rt->api.get(),
                                                                          io_ex,
                                                                          std::move(ws_opts),
                                                                          core_ex,
                                                                          rt->catalog.get(),
                                                                          rt->accounts.get(),
                                                                          rt->tick_store.get(),
                                                                          std::move(auth_opts),
                                                                          rt->audit,
                                                                          rt->continuous.get(),
                                                                          &io);
        auto listen_result          = rt->http->listen(cfg.serve.bind, cfg.serve.port);
        if (!listen_result) {
            SPDLOG_CRITICAL("[node] HTTP serve failed: {} ({})",
                            listen_result.error().body.dump(),
                            serve::serve_error_name(listen_result.error().code));
            io.stop();
            co_return;
        }
        SPDLOG_INFO("[node] HTTP serve on http://{}:{}/ (ws {}, auth {})",
                    cfg.serve.bind,
                    rt->http->port(),
                    cfg.serve.ws.path,
                    cfg.serve.auth.enabled ? "enabled" : "disabled");
        co_return;
    };

    co_spawn_logged(core_ex, bootstrap, "node.bootstrap");

    // 优雅退出。
    asio::signal_set signals(io, SIGINT, SIGTERM);
    signals.async_wait([&](boost::system::error_code ec, int sig) {
        if (!ec) {
            SPDLOG_INFO("[node] received signal {}, shutting down", sig);
            io.stop();
        }
    });

    SPDLOG_INFO("[node] running with {} io worker thread(s)", cfg.runtime.threads);
    run_io_context(io, cfg.runtime.threads);

    // 收尾：关闭 serve 与 TqApi，驱动 io 跑完后台协程后再析构。
    if (rt->http) {
        rt->http->stop();
    }
    if (rt->remote_auth) {
        rt->remote_auth->stop();
    }
    if (rt->remote_metrics) {
        rt->remote_metrics->stop();
    }
    if (rt->accounts) {
        rt->accounts->close();
    } else if (rt->api) {
        rt->api->close();
    }
    if (rt->catalog) {
        rt->catalog->stop();
    }
    io.restart();
    io.run_for(std::chrono::milliseconds(200)); // 排空 close 触发的回调
    if (rt->tick_store) {
        rt->tick_store->flush();
        rt->tick_store->stop();
    }
    if (rt->kline_store) {
        rt->kline_store->flush();
        rt->kline_store->stop();
    }
    // HolidayCalendar has a process-wide refresh thread. Stop it before main
    // returns; otherwise static teardown may race with an in-flight download
    // and abort with SIGSEGV (seen on GitHub's faster shutdown path).
    tqsdk::HolidayCalendar::global().stop();
    SPDLOG_INFO("[node] exited");
    return 0;
}
