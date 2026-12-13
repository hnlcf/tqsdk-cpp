#include "tqsdk/gateway/ctp/ctp_md_gateway.h"
#include "tqsdk/gateway/ctp/ctp_td_gateway.h"

#include <boost/asio/co_spawn.hpp>
#include <boost/asio/detached.hpp>
#include <boost/asio/io_context.hpp>
#include <boost/asio/post.hpp>
#include <boost/asio/signal_set.hpp>
#include <boost/asio/use_awaitable.hpp>

#include <nlohmann/json.hpp>

#include <fstream>
#include <iostream>
#include <mutex>
#include <thread>

namespace asio = boost::asio;
using json     = nlohmann::json;

namespace {

std::mutex output_mutex;

void emit(const json& value) {
    std::lock_guard lock(output_mutex);
    std::cout << value.dump() << '\n' << std::flush;
}

json event_payload(const tqsdk::MarketDataEvent& event) {
    json out = {{"type", "md"}, {"data", event.payload}};
    switch (event.kind) {
    case tqsdk::MarketDataEvent::Kind::Diff:
    case tqsdk::MarketDataEvent::Kind::Kline:
        out["kind"] = "diff";
        break;
    case tqsdk::MarketDataEvent::Kind::Disconnected:
        out["kind"] = "disconnected";
        break;
    case tqsdk::MarketDataEvent::Kind::Error:
        out["kind"]  = "error";
        out["error"] = event.error_msg;
        break;
    }
    return out;
}

json event_payload(const tqsdk::TradeEvent& event) {
    json out = {{"type", "td"}, {"data", event.payload}, {"ready", event.ready}};
    switch (event.kind) {
    case tqsdk::TradeEvent::Kind::Diff:
        out["kind"] = "diff";
        break;
    case tqsdk::TradeEvent::Kind::Snapshot:
        out["kind"] = "snapshot";
        break;
    case tqsdk::TradeEvent::Kind::Ack:
        out["kind"] = "ack";
        out["ack"]  = {{"success", event.ack.success},
                       {"order_id", event.ack.order_id},
                       {"error_msg", event.ack.error_msg}};
        break;
    case tqsdk::TradeEvent::Kind::Error:
        out["kind"]  = "error";
        out["error"] = event.error_msg;
        break;
    case tqsdk::TradeEvent::Kind::Disconnected:
        out["kind"] = "disconnected";
        break;
    }
    return out;
}

tqsdk::CtpConfig parse_config(const json& value) {
    tqsdk::CtpConfig cfg;
    cfg.broker_id  = value.value("broker_id", "");
    cfg.user_id    = value.value("user_id", "");
    cfg.password   = value.value("password", "");
    cfg.auth_code  = value.value("auth_code", "");
    cfg.app_id     = value.value("app_id", "");
    cfg.td_front   = value.value("td_front", "");
    cfg.md_front   = value.value("md_front", "");
    cfg.flow_path  = value.value("flow_path", "/tmp/tqsdk_ctp");
    cfg.order_interval = std::chrono::milliseconds(value.value("order_interval_ms", 100));
    cfg.front_timeout  = std::chrono::milliseconds(value.value("front_timeout_ms", 30000));
    return cfg;
}

asio::awaitable<void> handle_command(tqsdk::CtpMdGateway& md, tqsdk::CtpTdGateway& td, json cmd) {
    const auto op = cmd.value("op", "");
    try {
        if (op == "subscribe") {
            co_await md.subscribe(cmd.value("symbols", std::vector<std::string>{}));
        } else if (op == "release") {
            std::vector<std::pair<std::string, int64_t>> klines;
            for (const auto& item : cmd.value("klines", json::array())) {
                klines.emplace_back(item.at(0).get<std::string>(), item.at(1).get<int64_t>());
            }
            co_await md.release(cmd.value("symbols", std::vector<std::string>{}), klines);
        } else if (op == "insert") {
            auto req = cmd.at("order").get<tqsdk::InsertOrderReq>();
            auto ack = co_await td.insert_order(req, cmd.at("rid").get<std::string>());
            emit({{"type", "ack"},
                  {"rid", cmd.at("rid")},
                  {"success", ack.success},
                  {"order_id", ack.order_id},
                  {"error_msg", ack.error_msg}});
        } else if (op == "cancel") {
            tqsdk::CancelOrderReq req;
            req.order_id          = cmd.at("order_id").get<std::string>();
            req.exchange_order_id = cmd.value("exchange_order_id", "");
            auto ack              = co_await td.cancel_order(req);
            emit({{"type", "ack"},
                  {"rid", req.order_id},
                  {"success", ack.success},
                  {"order_id", ack.order_id},
                  {"error_msg", ack.error_msg}});
        } else if (op == "snapshot") {
            asio::steady_timer wait(co_await asio::this_coro::executor);
            for (int i = 0; i < 300 && !td.snapshot_ready(); ++i) {
                wait.expires_after(std::chrono::milliseconds(100));
                boost::system::error_code ec;
                co_await wait.async_wait(asio::redirect_error(asio::use_awaitable, ec));
            }
            emit({{"type", "snapshot"}, {"data", td.snapshot()}, {"ready", td.snapshot_ready()}});
        } else if (op == "service") {
            auto result = co_await td.request_service(cmd.value("service", ""),
                                                      cmd.value("method", ""),
                                                      cmd.value("params", json::object()),
                                                      std::chrono::milliseconds(cmd.value("timeout_ms", 15000)));
            emit({{"type", "service"},
                  {"rid", cmd.at("rid")},
                  {"ok", result.ok},
                  {"result", result.result},
                  {"error", result.error}});
        }
    } catch (const std::exception& error) {
        emit({{"type", "error"}, {"error", error.what()}});
    }
    co_return;
}

} // namespace

int main(int argc, char** argv) {
    if (argc < 2) {
        std::cerr << "usage: tqsdk-ctp-shim <config.json>\n";
        return 2;
    }
    std::ifstream input(argv[1]);
    if (!input) {
        std::cerr << "cannot read config: " << argv[1] << '\n';
        return 2;
    }
    json config;
    input >> config;
    auto cfg = parse_config(config);

    asio::io_context io;
    auto executor = io.get_executor();
    tqsdk::CtpMdGateway md(executor, cfg);
    tqsdk::CtpTdGateway td(executor, cfg);

    const bool enable_md = config.value("enable_md", true);
    const bool enable_td = config.value("enable_td", true);
    if (enable_md) {
        asio::co_spawn(io, md.start(), asio::detached);
        asio::co_spawn(
            io,
            [&]() -> asio::awaitable<void> {
                while (auto event = co_await md.output().async_receive()) {
                    emit(event_payload(*event));
                }
            },
            asio::detached);
    }
    if (enable_td) {
        asio::co_spawn(io, td.start(), asio::detached);
        asio::co_spawn(
            io,
            [&]() -> asio::awaitable<void> {
                while (auto event = co_await td.event_output().async_receive()) {
                    emit(event_payload(*event));
                }
            },
            asio::detached);
    }

    std::thread stdin_thread([&] {
        std::string line;
        while (std::getline(std::cin, line)) {
            if (line.empty()) {
                continue;
            }
            try {
                auto command = json::parse(line);
                asio::post(io, [&, command = std::move(command)]() mutable {
                    asio::co_spawn(io, handle_command(md, td, std::move(command)), asio::detached);
                });
            } catch (const std::exception& error) {
                emit({{"type", "error"}, {"error", error.what()}});
            }
        }
    });
    stdin_thread.detach();

    asio::signal_set signals(io, SIGINT, SIGTERM);
    signals.async_wait([&](const boost::system::error_code&, int) {
        asio::co_spawn(io, md.stop(), asio::detached);
        asio::co_spawn(io, td.stop(), asio::detached);
        io.stop();
    });
    io.run();
    return 0;
}
