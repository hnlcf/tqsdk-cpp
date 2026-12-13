#include "ipc_capture.h"

#include "tqsdk/ipc/protocol.h"

namespace capture {
namespace {

using namespace tqsdk;

std::vector<uint8_t>
frame_header(ipc::FrameType type, ipc::FrameEncoding encoding, std::size_t payload_size) {
    const auto           length = static_cast<uint32_t>(payload_size + 2);
    std::vector<uint8_t> header;
    header.reserve(6);
    header.push_back(static_cast<uint8_t>((length >> 24) & 0xff));
    header.push_back(static_cast<uint8_t>((length >> 16) & 0xff));
    header.push_back(static_cast<uint8_t>((length >> 8) & 0xff));
    header.push_back(static_cast<uint8_t>(length & 0xff));
    header.push_back(static_cast<uint8_t>(type));
    header.push_back(static_cast<uint8_t>(encoding));
    return header;
}

template <ipc::FrameType T, typename Body>
void add_case(std::vector<json>& records,
              std::string        case_id,
              const Body&        body,
              json               assertions = json::object()) {
    for (const auto encoding : {ipc::FrameEncoding::Json, ipc::FrameEncoding::MessagePack}) {
        auto [actual_encoding, payload] = ipc::encode_frame<T>(body, encoding);
        ipc::ReceivedFrame frame{T, actual_encoding, payload};
        const auto         decoded_body = ipc::decode_as<T>(frame);
        json               decoded      = decoded_body;

        json record = {
            {"case_id",
             case_id + "." + (encoding == ipc::FrameEncoding::Json ? "json" : "msgpack")},
            {"kind", "ipc"},
            {"frame_type", std::string(magic_enum::enum_name(T))},
            {"frame_type_code", static_cast<int>(T)},
            {"encoding", encoding == ipc::FrameEncoding::Json ? "json" : "msgpack"},
            {"encoding_code", static_cast<int>(actual_encoding)},
            {"header_hex", hex_bytes(frame_header(T, actual_encoding, payload.size()))},
            {"payload_len", payload.size()},
            {"payload_hex", hex_bytes(payload)},
            {"decoded", std::move(decoded)},
            {"compare", "exact"},
            {"volatile_paths", json::array()},
        };
        if (!assertions.empty()) {
            record["assertions"] = assertions;
        }
        records.push_back(std::move(record));
    }
}

json quote_diff() {
    return json{{"quotes",
                 {{"SHFE.rb2701",
                   {{"datetime", "2023-11-14 22:13:20.000000"},
                    {"last_price", 3800.0},
                    {"volume", 42},
                    {"bid_price1", 3799.0},
                    {"ask_price1", 3801.0}}}}}};
}

json kline_diff() {
    return json{{"klines",
                 {{"SHFE.rb2701",
                   {{"60000000000",
                     {{"reset", true},
                      {"bars",
                       json::array({json{{"datetime", 1700000000000000000LL},
                                         {"open", 3800.0},
                                         {"high", 3805.0},
                                         {"low", 3795.0},
                                         {"close", 3802.0},
                                         {"volume", 100},
                                         {"open_oi", 10},
                                         {"close_oi", 12}}})}}}}}}}};
}

json trade_diff() {
    json order       = json{{"order_id", "rid-golden-1"},
                            {"instrument_id", "SHFE.rb2701"},
                            {"exchange_id", "SHFE"},
                            {"direction", "BUY"},
                            {"offset", "OPEN"},
                            {"price_type", "LIMIT"},
                            {"limit_price", 3800.0},
                            {"volume_orign", 1},
                            {"volume_left", 1},
                            {"status", "ALIVE"}};
    json user        = json::object();
    user["orders"]   = json{{"rid-golden-1", std::move(order)}};
    user["accounts"] = json{{"CNY", json{{"currency", "CNY"}, {"balance", 1000000.0}}}};
    json account_map = json::object();
    account_map[""]  = json{{"user", std::move(user)}};
    return json{{"trade", std::move(account_map)}};
}

json trade_snapshot_data() {
    json user         = json::object();
    user["orders"]    = json::object();
    user["trades"]    = json::object();
    user["positions"] = json::object();
    user["accounts"]  = json{{"CNY",
                              json{{"currency", "CNY"},
                                   {"pre_balance", 1000000.0},
                                   {"balance", 1000000.0},
                                   {"available", 1000000.0}}}};
    json account_map  = json::object();
    account_map[""]   = json{{"user", std::move(user)}};
    return json{{"reset", true}, {"trade", std::move(account_map)}};
}

} // namespace

bool capture_ipc(std::vector<json>& records, std::string& error) {
    try {
        ipc::HelloBody hello;
        hello.version = ipc::kIpcProtocolVersion;
        hello.role    = ipc::IpcRole::Gateway;
        hello.name    = "gw-golden";
        add_case<ipc::FrameType::Hello>(records, "ipc.hello", hello);

        ipc::HelloAckBody hello_ack{true, ""};
        add_case<ipc::FrameType::HelloAck>(records, "ipc.hello_ack", hello_ack);

        ipc::SubscribeBody subscribe;
        subscribe.symbols = {"SHFE.rb2701", "DCE.i2701"};
        subscribe.klines  = {{"SHFE.rb2701", 60'000'000'000LL, 200},
                             {"DCE.i2701", 300'000'000'000LL, 50}};
        subscribe.release = false;
        add_case<ipc::FrameType::Subscribe>(records, "ipc.subscribe", subscribe);

        ipc::SubscribeBody release = subscribe;
        release.release            = true;
        release.symbols            = {"SHFE.rb2701"};
        release.klines             = {};
        add_case<ipc::FrameType::Subscribe>(records, "ipc.subscribe_release", release);

        ipc::SubscribeAckBody subscribe_ack{true, ""};
        add_case<ipc::FrameType::SubscribeAck>(records, "ipc.subscribe_ack", subscribe_ack);

        ipc::ResumeBody resume{"epoch-golden-1", 41, 7};
        add_case<ipc::FrameType::Resume>(records, "ipc.resume", resume);

        ipc::ResumeAckBody resume_ack;
        resume_ack.epoch                = "epoch-golden-1";
        resume_ack.md_replay            = true;
        resume_ack.td_replay            = false;
        resume_ack.md_from_seq          = 41;
        resume_ack.td_from_seq          = 7;
        resume_ack.td_snapshot_required = true;
        resume_ack.error                = "";
        add_case<ipc::FrameType::ResumeAck>(records, "ipc.resume_ack", resume_ack);

        ipc::MarketDataPushBody md_quote;
        md_quote.meta = {"epoch-golden-1", 42};
        md_quote.kind = ipc::MdPushKind::Diff;
        md_quote.data = quote_diff();
        add_case<ipc::FrameType::MarketDataPush>(records, "ipc.market_data_quote", md_quote);

        ipc::MarketDataPushBody md_kline = md_quote;
        md_kline.kind                    = ipc::MdPushKind::Kline;
        md_kline.data                    = kline_diff();
        add_case<ipc::FrameType::MarketDataPush>(records, "ipc.market_data_kline", md_kline);

        ipc::TradePushBody trade_push;
        trade_push.meta = {"epoch-golden-1", 8};
        trade_push.kind = ipc::TradePushKind::Diff;
        trade_push.data = trade_diff();
        add_case<ipc::FrameType::TradePush>(records, "ipc.trade_push", trade_push);

        ipc::TradeSnapshotBody trade_snapshot;
        trade_snapshot.meta  = {"epoch-golden-1", 9};
        trade_snapshot.data  = trade_snapshot_data();
        trade_snapshot.ready = true;
        add_case<ipc::FrameType::TradeSnapshot>(records, "ipc.trade_snapshot", trade_snapshot);

        ipc::CommandBody insert_limit;
        insert_limit.op                   = ipc::CommandOp::InsertOrder;
        insert_limit.rid                  = "rid-golden-1";
        insert_limit.insert.instrument_id = "SHFE.rb2701";
        insert_limit.insert.exchange_id   = "SHFE";
        insert_limit.insert.direction     = Direction::BUY;
        insert_limit.insert.offset        = Offset::OPEN;
        insert_limit.insert.price_type    = PriceType::LIMIT;
        insert_limit.insert.limit_price   = 3800.5;
        insert_limit.insert.time_cond     = TimeCondition::GFD;
        insert_limit.insert.volume_cond   = VolumeCondition::ANY;
        insert_limit.insert.volume        = 2;
        insert_limit.insert.min_volume    = 0;
        add_case<ipc::FrameType::Command>(records, "ipc.command_insert_limit", insert_limit);

        ipc::CommandBody insert_market   = insert_limit;
        insert_market.rid                = "rid-golden-market";
        insert_market.insert.price_type  = PriceType::ANY;
        insert_market.insert.limit_price = kUnknownDouble;
        insert_market.insert.time_cond   = TimeCondition::IOC;
        insert_market.insert.volume      = 1;
        add_case<ipc::FrameType::Command>(records,
                                          "ipc.command_insert_unknown_price",
                                          insert_market,
                                          json{{"limit_price_nonfinite", true}});

        ipc::CommandBody cancel;
        cancel.op                       = ipc::CommandOp::CancelOrder;
        cancel.rid                      = "rid-golden-1";
        cancel.cancel.order_id          = "rid-golden-1";
        cancel.cancel.exchange_order_id = "ex-golden-1";
        add_case<ipc::FrameType::Command>(records, "ipc.command_cancel", cancel);

        ipc::CommandAckBody command_ack;
        command_ack.ack.success   = false;
        command_ack.ack.order_id  = "rid-golden-1";
        command_ack.ack.error_msg = "rejected by exchange";
        add_case<ipc::FrameType::CommandAck>(records, "ipc.command_ack", command_ack);

        ipc::GatewayEventBody gateway_event;
        gateway_event.kind = ipc::GatewayEventKind::Error;
        gateway_event.text = "tcp reset by peer";
        add_case<ipc::FrameType::GatewayEvent>(records, "ipc.gateway_event", gateway_event);

        add_case<ipc::FrameType::Heartbeat>(records, "ipc.heartbeat", ipc::HeartbeatBody{});
        add_case<ipc::FrameType::HeartbeatAck>(records, "ipc.heartbeat_ack", ipc::HeartbeatBody{});

        ipc::GoodbyeBody goodbye{"shutdown"};
        add_case<ipc::FrameType::Goodbye>(records, "ipc.goodbye", goodbye);

        ipc::ServiceRequest auth_request;
        auth_request.rid     = 7;
        auth_request.service = "auth";
        auth_request.method  = "snapshot";
        auth_request.params  = json::object();
        add_case<ipc::FrameType::ServiceRequest>(
            records, "ipc.service_request_auth_snapshot", auth_request);

        ipc::ServiceResponse auth_response;
        auth_response.rid    = 7;
        auth_response.ok     = true;
        auth_response.result = json{{"enabled", true},
                                    {"logged_in", true},
                                    {"user_name", "golden"},
                                    {"user_agent", "tqsdk-golden"},
                                    {"auth_id", "auth-golden"},
                                    {"product_type", "FUTURE"},
                                    {"expire_days", 30},
                                    {"grants", "{\"features\":[],\"accounts\":[]}"},
                                    {"last_error", ""},
                                    {"catalog_token_enabled", true}};
        auth_response.error  = "";
        add_case<ipc::FrameType::ServiceResponse>(
            records, "ipc.service_response_auth_snapshot", auth_response);

        ipc::OpaqueBody snapshot_body{json{{"quotes", json::object()}}};
        add_case<ipc::FrameType::Snapshot>(records, "ipc.reserved_snapshot", snapshot_body);

        ipc::OpaqueBody diff_body{json{{"trade", json::object()}}};
        add_case<ipc::FrameType::Diff>(records, "ipc.reserved_diff", diff_body);

        ipc::OpaqueBody query_body{json{{"orders", json::array()}}};
        add_case<ipc::FrameType::QueryOrders>(records, "ipc.reserved_query_orders", query_body);

        ipc::OpaqueBody query_ack_body{json{{"orders", json::array()}}};
        add_case<ipc::FrameType::QueryOrdersAck>(
            records, "ipc.reserved_query_orders_ack", query_ack_body);

        return true;
    } catch (const std::exception& e) {
        error = fmt::format("IPC capture failed: {}", e.what());
        return false;
    }
}

} // namespace capture
