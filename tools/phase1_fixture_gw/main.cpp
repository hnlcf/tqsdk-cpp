#include "tqsdk/adapters/mock/mock_md_gateway.h"
#include "tqsdk/adapters/sim/sim_td_gateway.h"
#include "tqsdk/base/util/log.h"
#include "tqsdk/gateway/gateway_host.h"
#include "tqsdk/ipc/event_bus.h"
#include "tqsdk/ipc/gateway_server.h"
#include "tqsdk/ipc/ipc_session.h"
#include "tqsdk/ipc/tcp_channel.h"

#include <boost/asio/signal_set.hpp>
#include <chrono>
#include <cstdlib>
#include <functional>
#include <iostream>
#include <memory>
#include <string>

namespace {

using namespace tqsdk;
using tcp = boost::asio::ip::tcp;

struct Args {
    uint16_t    port        = 14321;
    std::string symbol      = "SHFE.rb2701";
    double      price       = 3800.0;
    int         interval_ms = 200;
    bool        no_order    = false;
};

Args parse_args(int argc, char** argv) {
    Args args;
    for (int index = 1; index < argc; ++index) {
        const std::string arg = argv[index];
        const auto next = [&](const char* name) -> std::string {
            if (index + 1 >= argc) {
                std::cerr << name << " requires a value\n";
                std::exit(2);
            }
            return argv[++index];
        };
        if (arg == "--port") {
            args.port = static_cast<uint16_t>(std::stoi(next("--port")));
        } else if (arg == "--symbol") {
            args.symbol = next("--symbol");
        } else if (arg == "--price") {
            args.price = std::stod(next("--price"));
        } else if (arg == "--interval-ms") {
            args.interval_ms = std::stoi(next("--interval-ms"));
        } else if (arg == "--no-order") {
            args.no_order = true;
        } else if (arg == "--help" || arg == "-h") {
            std::cout << "tqsdk-phase1-fixture-gw --port 14321 --symbol SHFE.rb2701 "
                         "--price 3800 --interval-ms 200\n";
            std::exit(0);
        } else {
            std::cerr << "unknown argument: " << arg << "\n";
            std::exit(2);
        }
    }
    return args;
}

} // namespace

int main(int argc, char** argv) {
    const Args args = parse_args(argc, argv);
    tqsdk::setup_logging(tqsdk::LogOptions{"info"});

    asio::io_context io;
    auto             ex = asio::make_strand(io);

    auto md_owner = std::make_unique<MockMdGateway>(ex);
    auto td_owner = std::make_unique<SimTdGateway>(ex, 1'000'000.0);
    MockMdGateway* md = md_owner.get();
    SimTdGateway*  td = td_owner.get();

    ContractSpec spec;
    spec.volume_multiple = 10.0;
    spec.price_tick      = 1.0;
    spec.margin_rate     = 0.1;
    td->set_contract_spec(args.symbol, spec);
    td->on_tick(args.symbol, args.price);

    auto host = std::make_shared<GatewayHost>(
        std::move(md_owner), std::move(td_owner), nullptr, ex);
    auto md_bus = std::make_shared<ipc::EventBus<MarketDataEvent>>(host->md()->output(), ex);
    auto td_bus = std::make_shared<ipc::EventBus<TradeEvent>>(host->td()->event_output(), ex);
    md_bus->start();
    td_bus->start();

    asio::co_spawn(
        ex,
        [md]() -> asio::awaitable<void> { co_await md->start(); },
        asio::detached);
    asio::co_spawn(
        ex,
        [td]() -> asio::awaitable<void> { co_await td->start(); },
        asio::detached);

    auto acceptor = std::make_shared<tcp::acceptor>(
        io, tcp::endpoint{asio::ip::make_address("127.0.0.1"), args.port});
    std::cout << "fixture gateway listening on 127.0.0.1:"
              << acceptor->local_endpoint().port() << "\n";

    const auto on_accept = [ex, io_ex = io.get_executor(), host, md_bus, td_bus](
                               std::unique_ptr<ipc::IIpcChannel> channel) {
        ipc::IpcSession::Options opts;
        opts.local_role         = ipc::IpcRole::Gateway;
        opts.local_name         = "fixture-gw";
        opts.handshake_timeout  = std::chrono::seconds(5);
        opts.heartbeat_interval = std::chrono::seconds(5);
        opts.heartbeat_timeout  = std::chrono::seconds(15);
        opts.encoding           = ipc::FrameEncoding::MessagePack;

        auto srv_ex  = asio::make_strand(io_ex);
        auto session = std::make_unique<ipc::IpcSession>(std::move(channel), srv_ex, opts);
        asio::co_spawn(
            srv_ex,
            [session = std::move(session),
             srv_ex,
             gateway_ex = ex,
             host,
             md_bus,
             td_bus]() mutable -> asio::awaitable<void> {
                auto started = co_await session->start();
                if (!started) {
                    SPDLOG_WARN("[fixture-gw] handshake failed: {}", started.error().detail);
                    co_return;
                }
                auto server = std::make_shared<ipc::GatewayIpcServer>(
                    std::move(session),
                    host.get(),
                    srv_ex,
                    gateway_ex,
                    ipc::GatewayIpcServer::Options{});
                server->attach_buses(md_bus.get(), td_bus.get());
                server->start();
                while (server->is_open()) {
                    asio::steady_timer timer(co_await asio::this_coro::executor,
                                             std::chrono::milliseconds(200));
                    boost::system::error_code ec;
                    co_await timer.async_wait(asio::redirect_error(asio::use_awaitable, ec));
                }
                server->close();
                co_return;
            },
            asio::detached);
    };

    asio::co_spawn(
        ex,
        [acceptor, on_accept]() -> asio::awaitable<void> {
            for (;;) {
                boost::system::error_code ec;
                auto socket = co_await acceptor->async_accept(
                    asio::redirect_error(asio::use_awaitable, ec));
                if (ec) {
                    co_return;
                }
                std::cout << "fixture gateway accepted node\n";
                on_accept(std::make_unique<ipc::TcpChannel>(std::move(socket)));
            }
        },
        asio::detached);

    // Deterministic market data stream. Every node connection receives the same
    // EventBus fanout, so C++ and Rust nodes can be diffed against each other.
    auto quote_timer = std::make_shared<asio::steady_timer>(ex);
    std::function<void()> inject_quote;
    inject_quote = [=, &inject_quote]() {
        md->inject(nlohmann::json{
            {"quotes",
             {{args.symbol,
               {{"datetime", "2023-11-14 22:13:20.000000"},
                {"last_price", args.price},
                {"volume", 42},
                {"upper_limit", args.price + 200.0},
                {"lower_limit", args.price - 200.0},
                {"bid_price1", args.price},
                {"ask_price1", args.price + 1.0}}}}}});
        quote_timer->expires_after(std::chrono::milliseconds(args.interval_ms));
        quote_timer->async_wait([&inject_quote](boost::system::error_code ec) {
            if (!ec) {
                inject_quote();
            }
        });
    };
    inject_quote();

    // One deterministic SimTd fill after the first quote fanout.
    auto order_timer = std::make_shared<asio::steady_timer>(ex);
    order_timer->expires_after(std::chrono::milliseconds(800));
    order_timer->async_wait([td, args, ex](boost::system::error_code ec) {
        if (ec || args.no_order) {
            return;
        }
        InsertOrderReq request;
        request.instrument_id = args.symbol;
        request.direction     = Direction::BUY;
        request.offset        = Offset::OPEN;
        request.price_type    = PriceType::ANY;
        request.time_cond     = TimeCondition::IOC;
        request.volume        = 1;
        asio::co_spawn(
            ex,
            [td, request]() -> asio::awaitable<void> {
                const auto ack = co_await td->insert_order(request, "fixture-order-1");
                SPDLOG_INFO("[fixture-gw] sim order ack ok={} error='{}'",
                            ack.success,
                            ack.error_msg);
            },
            asio::detached);
    });

    asio::signal_set signals(io, SIGINT, SIGTERM);
    signals.async_wait([&](boost::system::error_code ec, int) {
        if (!ec) {
            boost::system::error_code ignored;
            acceptor->close(ignored);
            quote_timer->cancel();
            md_bus->stop();
            td_bus->stop();
            io.stop();
        }
    });

    io.run();
    return 0;
}
