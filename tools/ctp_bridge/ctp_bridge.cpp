#include "tqsdk/ctp_bridge.h"

#include "tqsdk/gateway/ctp/ctp_md_gateway.h"
#include "tqsdk/gateway/ctp/ctp_td_gateway.h"

#include <boost/asio/co_spawn.hpp>
#include <boost/asio/detached.hpp>
#include <boost/asio/io_context.hpp>
#include <boost/asio/post.hpp>

#include <nlohmann/json.hpp>

#include <atomic>
#include <chrono>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <utility>
#include <vector>

namespace asio = boost::asio;
using namespace tqsdk;
using json = nlohmann::json;

struct TqCtpBridge {
    CtpConfig config;
    TqCtpEventCallback callback = nullptr;
    void* user = nullptr;
    std::mutex emit_mutex;
    std::atomic<bool> started{false};
    asio::io_context io;
    std::unique_ptr<CtpMdGateway> md;
    std::unique_ptr<CtpTdGateway> td;
    std::thread thread;

    void emit(const json& value) {
        std::lock_guard lock(emit_mutex);
        if (callback == nullptr) {
            return;
        }
        const std::string text = value.dump();
        callback(user, text.c_str());
    }
};

namespace {

json md_event(const MarketDataEvent& event) {
    json out = {{"type", "md"}, {"data", event.payload}};
    switch (event.kind) {
    case MarketDataEvent::Kind::Diff:
    case MarketDataEvent::Kind::Kline:
        out["kind"] = "diff";
        break;
    case MarketDataEvent::Kind::Disconnected:
        out["kind"] = "disconnected";
        break;
    case MarketDataEvent::Kind::Error:
        out["kind"] = "error";
        out["error"] = event.error_msg;
        break;
    }
    return out;
}

json td_event(const TradeEvent& event) {
    json out = {{"type", "td"}, {"data", event.payload}, {"ready", event.ready}};
    switch (event.kind) {
    case TradeEvent::Kind::Diff:
        out["kind"] = "diff";
        break;
    case TradeEvent::Kind::Snapshot:
        out["kind"] = "snapshot";
        break;
    case TradeEvent::Kind::Ack:
        out["kind"] = "ack";
        out["ack"] = {{"success", event.ack.success},
                       {"order_id", event.ack.order_id},
                       {"error_msg", event.ack.error_msg}};
        break;
    case TradeEvent::Kind::Error:
        out["kind"] = "error";
        out["error"] = event.error_msg;
        break;
    case TradeEvent::Kind::Disconnected:
        out["kind"] = "disconnected";
        break;
    }
    return out;
}

CtpConfig parse_config(const json& value) {
    CtpConfig cfg;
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

std::vector<std::string> parse_symbols(const json& value) {
    if (value.is_string()) {
        return {value.get<std::string>()};
    }
    if (value.is_array()) {
        return value.get<std::vector<std::string>>();
    }
    return {};
}

} // namespace

extern "C" TqCtpBridge* tq_ctp_create(const char* config_json) {
    if (config_json == nullptr) {
        return nullptr;
    }
    try {
        auto* bridge = new TqCtpBridge();
        bridge->config = parse_config(json::parse(config_json));
        return bridge;
    } catch (...) {
        return nullptr;
    }
}

extern "C" void tq_ctp_set_callback(TqCtpBridge* bridge,
                                     TqCtpEventCallback callback,
                                     void* user) {
    if (bridge == nullptr) {
        return;
    }
    std::lock_guard lock(bridge->emit_mutex);
    bridge->callback = callback;
    bridge->user = user;
}

extern "C" int tq_ctp_start(TqCtpBridge* bridge) {
    if (bridge == nullptr || bridge->started.exchange(true)) {
        return bridge == nullptr ? -1 : 0;
    }
    auto executor = bridge->io.get_executor();
    bridge->md = std::make_unique<CtpMdGateway>(executor, bridge->config);
    bridge->td = std::make_unique<CtpTdGateway>(executor, bridge->config);
    asio::co_spawn(bridge->io, bridge->md->start(), asio::detached);
    asio::co_spawn(bridge->io, bridge->td->start(), asio::detached);
    asio::co_spawn(
        bridge->io,
        [bridge]() -> asio::awaitable<void> {
            while (auto event = co_await bridge->md->output().async_receive()) {
                bridge->emit(md_event(*event));
            }
        },
        asio::detached);
    asio::co_spawn(
        bridge->io,
        [bridge]() -> asio::awaitable<void> {
            while (auto event = co_await bridge->td->event_output().async_receive()) {
                bridge->emit(td_event(*event));
            }
        },
        asio::detached);
    bridge->thread = std::thread([bridge] { bridge->io.run(); });
    return 0;
}

extern "C" void tq_ctp_stop(TqCtpBridge* bridge) {
    if (bridge == nullptr || !bridge->started.exchange(false)) {
        return;
    }
    if (bridge->md) {
        asio::co_spawn(bridge->io, bridge->md->stop(), asio::detached);
    }
    if (bridge->td) {
        asio::co_spawn(bridge->io, bridge->td->stop(), asio::detached);
    }
    asio::post(bridge->io, [bridge] { bridge->io.stop(); });
    if (bridge->thread.joinable()) {
        bridge->thread.join();
    }
}

extern "C" void tq_ctp_destroy(TqCtpBridge* bridge) {
    if (bridge == nullptr) {
        return;
    }
    tq_ctp_stop(bridge);
    delete bridge;
}

extern "C" int tq_ctp_subscribe_quotes(TqCtpBridge* bridge, const char* symbols_json) {
    if (bridge == nullptr || symbols_json == nullptr || !bridge->started.load()) {
        return -1;
    }
    try {
        auto symbols = parse_symbols(json::parse(symbols_json));
        asio::co_spawn(
            bridge->io,
            [bridge, symbols = std::move(symbols)]() -> asio::awaitable<void> {
                co_await bridge->md->subscribe(symbols);
            },
            asio::detached);
        return 0;
    } catch (...) {
        return -1;
    }
}

extern "C" int tq_ctp_release_quotes(TqCtpBridge* bridge, const char* symbols_json) {
    if (bridge == nullptr || symbols_json == nullptr || !bridge->started.load()) {
        return -1;
    }
    try {
        auto symbols = parse_symbols(json::parse(symbols_json));
        asio::co_spawn(
            bridge->io,
            [bridge, symbols = std::move(symbols)]() -> asio::awaitable<void> {
                co_await bridge->md->release(
                    symbols, std::vector<std::pair<std::string, int64_t>>{});
            },
            asio::detached);
        return 0;
    } catch (...) {
        return -1;
    }
}

extern "C" int tq_ctp_insert_order(TqCtpBridge* bridge, const char* request_json) {
    if (bridge == nullptr || request_json == nullptr || !bridge->started.load()) {
        return -1;
    }
    try {
        const json request = json::parse(request_json);
        const std::string rid = request.value("rid", "");
        const auto order = request.at("order").get<InsertOrderReq>();
        asio::co_spawn(
            bridge->io,
            [bridge, rid, order]() -> asio::awaitable<void> {
                const auto ack = co_await bridge->td->insert_order(order, rid);
                bridge->emit({{"type", "ack"},
                              {"rid", rid},
                              {"success", ack.success},
                              {"order_id", ack.order_id},
                              {"error_msg", ack.error_msg}});
            },
            asio::detached);
        return 0;
    } catch (...) {
        return -1;
    }
}

extern "C" int tq_ctp_cancel_order(TqCtpBridge* bridge, const char* request_json) {
    if (bridge == nullptr || request_json == nullptr || !bridge->started.load()) {
        return -1;
    }
    try {
        const json request = json::parse(request_json);
        CancelOrderReq cancel;
        cancel.order_id = request.value("order_id", "");
        cancel.exchange_order_id = request.value("exchange_order_id", "");
        asio::co_spawn(
            bridge->io,
            [bridge, cancel]() -> asio::awaitable<void> {
                const auto ack = co_await bridge->td->cancel_order(cancel);
                bridge->emit({{"type", "ack"},
                              {"rid", cancel.order_id},
                              {"success", ack.success},
                              {"order_id", ack.order_id},
                              {"error_msg", ack.error_msg}});
            },
            asio::detached);
        return 0;
    } catch (...) {
        return -1;
    }
}

extern "C" int tq_ctp_request_snapshot(TqCtpBridge* bridge) {
    if (bridge == nullptr || !bridge->started.load()) {
        return -1;
    }
    asio::post(bridge->io, [bridge] {
        bridge->emit({{"type", "snapshot"},
                      {"data", bridge->td->snapshot()},
                      {"ready", bridge->td->snapshot_ready()}});
    });
    return 0;
}

extern "C" int tq_ctp_request_service(TqCtpBridge* bridge, const char* request_json) {
    if (bridge == nullptr || request_json == nullptr || !bridge->started.load()) {
        return -1;
    }
    try {
        const json request = json::parse(request_json);
        const std::string rid = request.value("rid", "");
        asio::co_spawn(
            bridge->io,
            [bridge, request, rid]() -> asio::awaitable<void> {
                auto result = co_await bridge->td->request_service(
                    request.value("service", ""),
                    request.value("method", ""),
                    request.value("params", json::object()),
                    std::chrono::milliseconds(request.value("timeout_ms", 15000)));
                bridge->emit({{"type", "service"},
                              {"rid", rid},
                              {"ok", result.ok},
                              {"result", result.result},
                              {"error", result.error}});
            },
            asio::detached);
        return 0;
    } catch (...) {
        return -1;
    }
}
