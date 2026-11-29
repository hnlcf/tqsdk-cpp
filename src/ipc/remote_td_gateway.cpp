#include "tqsdk/ipc/remote_td_gateway.h"

#include "tqsdk/base/util/spawn_logged.h"

namespace tqsdk {
namespace ipc {

RemoteTdGateway::RemoteTdGateway(IpcClient&                client,
                                 asio::any_io_executor     ex,
                                 std::chrono::milliseconds ack_timeout,
                                 bool                      shfe_market_as_limit)
    : client_(client),
      ex_(ex),
      ch_(ex),
      ack_timeout_(ack_timeout),
      shfe_market_as_limit_(shfe_market_as_limit) {
    install_handlers();
}

RemoteTdGateway::RemoteTdGateway(std::shared_ptr<IpcClient> client,
                                 asio::any_io_executor      ex,
                                 std::chrono::milliseconds  ack_timeout,
                                 bool                       shfe_market_as_limit)
    : client_owner_(std::move(client)),
      client_(*client_owner_),
      ex_(ex),
      ch_(ex),
      ack_timeout_(ack_timeout),
      shfe_market_as_limit_(shfe_market_as_limit) {
    install_handlers();
}

RemoteTdGateway::~RemoteTdGateway() {
    // 清空自己在 client 上的处理器，避免 std::function 持有悬空 this。
    client_.set_td_handler(nullptr);
    client_.set_td_gap_handler(nullptr);
}

void RemoteTdGateway::install_handlers() {
    client_.set_td_handler([this](ReceivedFrame&& f) { on_frame(std::move(f)); });
    client_.set_td_gap_handler([this](const StreamGap& gap) {
        SPDLOG_WARN(
            "[RemoteTd] seq gap: epoch={} expected={} received={} missing={}; request replay",
            gap.epoch,
            gap.expected,
            gap.received,
            gap.missing);
        co_spawn_logged(
            ex_,
            [this, gap]() -> asio::awaitable<void> {
                ResumeBody body;
                body.epoch       = gap.epoch;
                body.md_next_seq = 0;
                body.td_next_seq = gap.expected;
                try {
                    (void)co_await client_.send_resume(body);
                } catch (const std::exception& e) {
                    SPDLOG_WARN("[RemoteTd] resume request failed: {}", e.what());
                }
            },
            "RemoteTd.resume");
    });
}

asio::awaitable<void> RemoteTdGateway::start() {
    co_return;
}

asio::awaitable<void> RemoteTdGateway::stop() {
    ch_.close();
    co_return;
}

asio::awaitable<CommandAck> RemoteTdGateway::insert_order(const InsertOrderReq& req,
                                                          const OrderId&        rid) {
    CommandBody body;
    body.op     = CommandOp::InsertOrder;
    body.rid    = rid;
    body.insert = req;
    auto result = co_await client_.send_command_and_wait(body, ack_timeout_, 2);
    if (!result) {
        co_return CommandAck{false,
                             rid,
                             fmt::format("{} ({})",
                                         result.error().detail,
                                         ipc::ipc_error_name(result.error().code))};
    }
    co_return *result;
}

asio::awaitable<CommandAck> RemoteTdGateway::cancel_order(const CancelOrderReq& req) {
    CommandBody body;
    body.op = CommandOp::CancelOrder;
    // 关联键：撤单以被撤单的 order_id 作为 rid（回执据此匹配等待者）。
    body.rid    = req.order_id;
    body.cancel = req;
    auto result = co_await client_.send_command_and_wait(body, ack_timeout_, 2);
    if (!result) {
        co_return CommandAck{false,
                             req.order_id,
                             fmt::format("{} ({})",
                                         result.error().detail,
                                         ipc::ipc_error_name(result.error().code))};
    }
    co_return *result;
}

asio::awaitable<TradingServiceResult> RemoteTdGateway::request_service(
    std::string service,
    std::string method,
    nlohmann::json params,
    std::chrono::milliseconds timeout) {
    ServiceRequest request;
    request.service = std::move(service);
    request.method  = std::move(method);
    request.params  = std::move(params);
    auto response   = co_await client_.request_service(request, timeout);
    if (!response) {
        co_return TradingServiceResult{
            false, nlohmann::json::object(), response.error().detail};
    }
    co_return TradingServiceResult{response->ok, response->result, response->error};
}

void RemoteTdGateway::push(TradeEvent ev) {
    co_spawn_logged(
        ex_,
        [this, e = std::move(ev)]() mutable -> asio::awaitable<void> {
            co_await ch_.async_send(std::move(e));
        },
        "RemoteTd.push");
}

TradingCalendar::Phase RemoteTdGateway::session_phase() const {
    const auto phase = calendar_.phase_at(std::chrono::system_clock::now());
    if ((phase == TradingCalendar::Phase::Open || phase == TradingCalendar::Phase::Break ||
         phase == TradingCalendar::Phase::PreOpen) &&
        !connected_.load(std::memory_order_relaxed)) {
        return TradingCalendar::Phase::Reconnecting;
    }
    return phase;
}

void RemoteTdGateway::on_frame(ReceivedFrame&& frame) {
    switch (frame.type) {
    case FrameType::TradeSnapshot: {
        try {
            auto body = decode_as<FrameType::TradeSnapshot>(frame);
            connected_.store(true, std::memory_order_relaxed);
            TradeEvent ev;
            ev.kind    = TradeEvent::Kind::Snapshot;
            ev.payload = std::move(body.data);
            ev.ready   = body.ready;
            push(std::move(ev));
        } catch (const std::exception& e) {
            SPDLOG_WARN("RemoteTdGateway: bad TradeSnapshot: {}", e.what());
        }
        break;
    }
    case FrameType::TradePush: {
        try {
            auto body = decode_as<FrameType::TradePush>(frame);
            connected_.store(true, std::memory_order_relaxed);
            TradeEvent ev;
            ev.kind    = TradeEvent::Kind::Diff;
            ev.payload = std::move(body.data);
            push(std::move(ev));
        } catch (const std::exception& e) {
            SPDLOG_WARN("RemoteTdGateway: bad TradePush: {}", e.what());
        }
        break;
    }
    case FrameType::CommandAck: {
        // 命令级即时回执：IpcClient 已完成 send_command_and_wait 的关联；
        // 这里额外把 Ack 作为 TradeEvent::Kind::Ack 推给上层（TqApi 可选消费）。
        try {
            auto body = decode_as<FrameType::CommandAck>(frame);
            connected_.store(true, std::memory_order_relaxed);
            TradeEvent ev;
            ev.kind = TradeEvent::Kind::Ack;
            ev.ack  = body.ack;
            push(std::move(ev));
        } catch (const std::exception& e) {
            SPDLOG_WARN("RemoteTdGateway: bad CommandAck: {}", e.what());
        }
        break;
    }
    case FrameType::GatewayEvent: {
        try {
            auto body = decode_as<FrameType::GatewayEvent>(frame);
            if (body.kind == GatewayEventKind::Connected) {
                connected_.store(true, std::memory_order_relaxed);
                return;
            }
            if (body.kind == GatewayEventKind::Disconnected) {
                connected_.store(false, std::memory_order_relaxed);
            }
            TradeEvent ev;
            if (body.kind == GatewayEventKind::Disconnected) {
                ev.kind = TradeEvent::Kind::Disconnected;
            } else {
                ev.kind      = TradeEvent::Kind::Error;
                ev.error_msg = body.text;
            }
            push(std::move(ev));
        } catch (const std::exception& e) {
            SPDLOG_WARN("RemoteTdGateway: bad GatewayEvent: {}", e.what());
        }
        break;
    }
    default:
        break;
    }
}

nlohmann::json RemoteTdGateway::metrics() const {
    return nlohmann::json{
        {"kind", "remote_td"},
        {"ack_timeout_ms", ack_timeout_.count()},
        {"ipc", client_.metrics_json()},
    };
}

} // namespace ipc
} // namespace tqsdk
