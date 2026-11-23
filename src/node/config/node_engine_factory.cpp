#include "tqsdk/node/config/node_engine_factory.h"

#include "tqsdk/adapters/archive/archive_md_gateway.h"
#include "tqsdk/adapters/sim/sim_td_gateway.h"
#include "tqsdk/adapters/tq/tq_md_gateway.h"
#include "tqsdk/base/util/spawn_logged.h"
#include "tqsdk/ipc/ipc_client.h"
#include "tqsdk/ipc/ipc_session.h"
#include "tqsdk/ipc/remote_md_gateway.h"
#include "tqsdk/ipc/remote_td_gateway.h"
#include "tqsdk/ipc/tcp_channel.h"
#include "tqsdk/ipc/tls_channel.h"
#include "tqsdk/ipc/tls_options.h"
#include "tqsdk/ipc/uds_channel.h"
#include "tqsdk/node/data/history_router.h"

namespace tqsdk {

namespace {

asio::awaitable<ipc::IpcResult<std::unique_ptr<ipc::IIpcChannel>>>
connect_channel(asio::io_context& ctx, const IpcConfig& cfg) {
    try {
        if (cfg.transport == IpcTransport::Uds) {
            if (cfg.socket.empty()) {
                co_return std::unexpected(ipc::IpcFailure{ipc::IpcErrorCode::connect,
                                                          "uds transport requires socket path"});
            }
            co_return std::unique_ptr<ipc::IIpcChannel>(ipc::UdsChannel::connect(ctx, cfg.socket));
        }
        if (cfg.tcp_host.empty() || cfg.tcp_port == 0) {
            co_return std::unexpected(ipc::IpcFailure{ipc::IpcErrorCode::connect,
                                                      "tcp transport requires host and port"});
        }
        if (cfg.tls.enabled) {
            auto channel = co_await ipc::TlsChannel::connect(
                ctx, cfg.tcp_host, cfg.tcp_port, make_ipc_tls_options(cfg, false));
            if (!channel) {
                co_return std::unexpected(channel.error());
            }
            co_return std::move(*channel);
        }
        co_return std::unique_ptr<ipc::IIpcChannel>(
            ipc::TcpChannel::connect(ctx, cfg.tcp_host, cfg.tcp_port));
    } catch (const std::exception& e) {
        co_return std::unexpected(ipc::IpcFailure{ipc::IpcErrorCode::connect,
                                                  fmt::format("connect failed: {}", e.what())});
    }
}

} // namespace

EngineConfig make_remote_engine_config(const IpcConfig& ipc, std::string account_id) {
    EngineConfig cfg;
    cfg.ipc      = ipc;
    cfg.ipc.name = fmt::format("node-{}", account_id.empty() ? "default" : std::move(account_id));
    cfg.md.kind  = MdKind::Remote;
    cfg.td.kind  = TdKind::Remote;
    return cfg;
}

namespace {

asio::awaitable<gateway::GatewayResult<EngineRuntime>>
make_engine_runtime_impl(asio::io_context&           ctx,
                         const EngineConfig&         cfg,
                         asio::any_io_executor       core_ex,
                         std::shared_ptr<KlineStore> kline_store,
                         bool                        expose_auth) noexcept {
    auto ex = core_ex ? std::move(core_ex) : asio::any_io_executor(ctx.get_executor());

    const bool need_md_remote = cfg.md.kind == MdKind::Remote;
    const bool need_td_remote = cfg.td.kind == TdKind::Remote;

    std::shared_ptr<ipc::IpcClient> client;
    if (need_md_remote || need_td_remote) {
        ipc::IpcSession::Options opts;
        opts.local_role         = ipc::IpcRole::Node;
        opts.local_name         = cfg.ipc.name;
        opts.handshake_timeout  = cfg.ipc.handshake_timeout;
        opts.heartbeat_interval = cfg.ipc.heartbeat_interval;
        opts.heartbeat_timeout  = cfg.ipc.heartbeat_timeout;
        opts.encoding           = cfg.ipc.encoding;

        auto endpoint        = cfg.ipc;
        auto session_factory = [&ctx, ex, endpoint, opts]()
            -> asio::awaitable<ipc::IpcResult<std::unique_ptr<ipc::IpcSession>>> {
            auto channel_result = co_await connect_channel(ctx, endpoint);
            if (!channel_result) {
                co_return std::unexpected(channel_result.error());
            }
            auto session = std::make_unique<ipc::IpcSession>(std::move(*channel_result), ex, opts);
            auto started = co_await session->start();
            if (!started) {
                co_return std::unexpected(started.error());
            }
            co_return session;
        };

        client              = std::make_shared<ipc::IpcClient>(session_factory, ex);
        auto connect_result = co_await client->connect();
        if (!connect_result) {
            co_return std::unexpected(gateway::GatewayError{
                gateway::GatewayErrorCode::connect,
                fmt::format("{} ({})",
                            connect_result.error().detail,
                            ipc::ipc_error_name(connect_result.error().code)),
            });
        }
    }

    std::unique_ptr<MarketDataGateway> md;
    std::unique_ptr<HistoryRouter>     history_router;
    switch (cfg.md.kind) {
    case MdKind::None:
    case MdKind::Mock:
    case MdKind::Ctp:
        md = nullptr;
        break;
    case MdKind::Tq:
        md = std::make_unique<TqMdGateway>(ex, cfg.md.tq.host, cfg.md.tq.port, cfg.md.tq.path);
        break;
    case MdKind::Remote:
        md = std::make_unique<ipc::RemoteMdGateway>(client, ex);
        break;
    case MdKind::Archive:
        md = std::make_unique<archive::ArchiveMdGateway>(
            ex, cfg.md.archive.endpoint, cfg.md.archive.token);
        break;
    case MdKind::Composite: {
        auto live =
            std::make_unique<TqMdGateway>(ex, cfg.md.tq.host, cfg.md.tq.port, cfg.md.tq.path);
        auto archive_provider = std::make_unique<archive::ArchiveMdGateway>(
            ex, cfg.md.archive.endpoint, cfg.md.archive.token);
        history_router = std::make_unique<HistoryRouter>(
            std::move(archive_provider), live.get(), cfg.md.archive_first, cfg.md.tq_fallback);
        md = std::move(live);
        break;
    }
    }

    if (!history_router && md && !cfg.md.archive.endpoint.empty() &&
        cfg.md.kind != MdKind::Archive) {
        auto archive_provider = std::make_unique<archive::ArchiveMdGateway>(
            ex, cfg.md.archive.endpoint, cfg.md.archive.token);
        history_router = std::make_unique<HistoryRouter>(
            std::move(archive_provider), md.get(), cfg.md.archive_first, cfg.md.tq_fallback);
    }

    std::unique_ptr<TradingGateway> td;
    switch (cfg.td.kind) {
    case TdKind::None:
    case TdKind::Mock:
    case TdKind::Ctp:
    case TdKind::Tq:
        td = nullptr;
        break;
    case TdKind::Sim: {
        auto sim = std::make_unique<SimTdGateway>(ex, cfg.td.sim.initial_balance);
        for (const auto& seed : cfg.td.sim.specs) {
            ContractSpec spec;
            spec.volume_multiple    = seed.volume_multiple;
            spec.price_tick         = seed.price_tick;
            spec.margin_rate        = seed.margin_rate;
            spec.commission_rate    = seed.commission_rate;
            spec.commission_per_lot = seed.commission_per_lot;
            sim->set_contract_spec(seed.symbol, spec);
        }
        for (const auto& [symbol, price] : cfg.td.sim.last_prices) {
            sim->on_tick(symbol, price);
        }
        td = std::move(sim);
        break;
    }
    case TdKind::Remote:
        td = std::make_unique<ipc::RemoteTdGateway>(
            client, ex, cfg.td.ack_timeout, cfg.td.shfe_market_as_limit);
        break;
    }

    if (client) {
        client->start();
    }

    EngineRuntime runtime;
    runtime.api = std::make_unique<TqApi>(
        ex, std::move(md), std::move(td), std::move(kline_store), std::move(history_router));
    if (client) {
        auto c = client;
        runtime.api->add_close_hook([c]() { c->stop(); });
        if (expose_auth) {
            runtime.auth    = std::make_shared<auth::RemoteAuthService>(client, ex);
            runtime.metrics = std::make_shared<ipc::RemoteMetricsService>(client, ex);
            runtime.api->set_gateway_metrics_provider(
                [metrics = runtime.metrics]() { return metrics->snapshot(); });
        }
    }
    runtime.api->start();
    co_return runtime;
}

} // namespace

asio::awaitable<gateway::GatewayResult<std::unique_ptr<TqApi>>>
make_tqapi(asio::io_context&           ctx,
           const EngineConfig&         cfg,
           asio::any_io_executor       core_ex,
           std::shared_ptr<KlineStore> kline_store) noexcept {
    auto result = co_await make_engine_runtime_impl(
        ctx, cfg, std::move(core_ex), std::move(kline_store), false);
    if (!result) {
        co_return std::unexpected(std::move(result.error()));
    }
    co_return std::move(result->api);
}

asio::awaitable<gateway::GatewayResult<EngineRuntime>>
make_engine_runtime(asio::io_context&           ctx,
                    const EngineConfig&         cfg,
                    asio::any_io_executor       core_ex,
                    std::shared_ptr<KlineStore> kline_store) noexcept {
    co_return co_await make_engine_runtime_impl(
        ctx, cfg, std::move(core_ex), std::move(kline_store), true);
}

asio::awaitable<gateway::GatewayResult<std::unique_ptr<TqApi>>>
try_make_tqapi(asio::io_context&           ctx,
               const EngineConfig&         cfg,
               asio::any_io_executor       core_ex,
               std::shared_ptr<KlineStore> kline_store) noexcept {
    co_return co_await make_tqapi(ctx, cfg, std::move(core_ex), std::move(kline_store));
}

} // namespace tqsdk
