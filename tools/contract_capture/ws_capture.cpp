#include "ws_capture.h"

#include "tqsdk/adapters/mock/mock_md_gateway.h"
#include "tqsdk/node/api/tqapi.h"
#include "tqsdk/node/serve/http_server.h"
#include "tqsdk/node/serve/ws_protocol.h"

namespace capture {
namespace {

using namespace tqsdk;

namespace beast_ws = boost::beast::websocket;
namespace http     = boost::beast::http;

json canonical_ws_json(const json& value) {
    json out = value;
    mask_field_recursive(out, "timestamp_ns", json(0));
    return out;
}

void add_server_message(std::vector<json>& records,
                        std::string        case_id,
                        std::string        message_type,
                        const auto&        message) {
    const auto text   = serve::serialize_ws_message(message);
    auto       parsed = serve::parse_ws_server_message(text);
    if (!parsed) {
        throw std::runtime_error(
            fmt::format("server message {} failed to parse: {}", case_id, parsed.error().detail));
    }
    json decoded = canonical_ws_json(json(message));
    records.push_back(json{
        {"case_id", case_id},
        {"kind", "ws"},
        {"direction", "server"},
        {"message_type", std::move(message_type)},
        {"text", decoded.dump()},
        {"decoded", decoded},
        {"compare", "exact"},
        {"volatile_paths", json::array({"timestamp_ns"})},
    });
}

void add_client_message(std::vector<json>& records,
                        std::string        case_id,
                        std::string        message_type,
                        const auto&        message) {
    const auto text   = serve::serialize_ws_message(message);
    auto       parsed = serve::parse_ws_client_message(text);
    if (!parsed) {
        throw std::runtime_error(
            fmt::format("client message {} failed to parse: {}", case_id, parsed.error().detail));
    }
    json decoded = json(message);
    records.push_back(json{
        {"case_id", case_id},
        {"kind", "ws"},
        {"direction", "client"},
        {"message_type", std::move(message_type)},
        {"text", decoded.dump()},
        {"decoded", decoded},
        {"compare", "exact"},
        {"volatile_paths", json::array()},
    });
}

json quote_flow_diff() {
    return json{
        {"quotes",
         {{"SHFE.rb2701",
           {{"datetime", "2023-11-14 22:13:20.000000"}, {"last_price", 3800.0}, {"volume", 42}}}}}};
}

struct WsFixture {
    asio::io_context                   io;
    asio::any_io_executor              core_ex;
    MockMdGateway*                     md = nullptr;
    std::unique_ptr<TqApi>             api;
    std::unique_ptr<serve::HttpServer> http;
    uint16_t                           port = 0;

    WsFixture()
        : core_ex(asio::make_strand(io)) {
        auto md_owner = std::make_unique<MockMdGateway>(core_ex);
        md            = md_owner.get();
        api           = std::make_unique<TqApi>(core_ex, std::move(md_owner), nullptr);
        api->start();
        http = std::make_unique<serve::HttpServer>(
            api.get(), io.get_executor(), serve::WsOptions{}, core_ex);
        if (!http->listen("127.0.0.1", 0)) {
            throw std::runtime_error("WS fixture failed to listen");
        }
        port = http->port();
    }

    ~WsFixture() { stop(); }

    void stop() {
        if (http) {
            http->stop();
        }
        if (api) {
            api->close();
        }
        drive_for(io, std::chrono::milliseconds(150));
        http.reset();
        api.reset();
        drive_for(io, std::chrono::milliseconds(50));
    }
};

class WsClient {
public:
    explicit WsClient(asio::io_context& io)
        : ws_(io) {}

    asio::awaitable<void> connect(std::string host, uint16_t port, std::string path) {
        asio::ip::tcp::endpoint endpoint{asio::ip::make_address(host), port};
        co_await ws_.next_layer().async_connect(endpoint, asio::use_awaitable);
        co_await ws_.async_handshake(host, path, asio::use_awaitable);
    }

    asio::awaitable<json> read_json() {
        buffer_.clear();
        co_await ws_.async_read(buffer_, asio::use_awaitable);
        std::string text   = boost::beast::buffers_to_string(buffer_.data());
        const bool  binary = ws_.got_binary();
        buffer_.consume(buffer_.size());
        if (binary) {
            co_return json::from_msgpack(text);
        }
        co_return json::parse(text);
    }

    asio::awaitable<void> send_json(json value) {
        const std::string text = value.dump();
        co_await ws_.async_write(asio::buffer(text), asio::use_awaitable);
    }

    asio::awaitable<void> close() {
        boost::system::error_code ec;
        co_await ws_.async_close(beast_ws::close_reason(beast_ws::close_code::normal),
                                 asio::redirect_error(asio::use_awaitable, ec));
    }

private:
    beast_ws::stream<asio::ip::tcp::socket> ws_;
    boost::beast::flat_buffer               buffer_;
};

void add_live_message(std::vector<json>& messages,
                      std::string        direction,
                      std::string        message_type,
                      json               value) {
    value = canonical_ws_json(value);
    messages.push_back(json{
        {"direction", std::move(direction)},
        {"message_type", std::move(message_type)},
        {"text", value.dump()},
        {"decoded", std::move(value)},
    });
}

} // namespace

bool capture_ws_messages(std::vector<json>& records, std::string& error) {
    try {
        serve::WsSubscribe subscribe;
        subscribe.symbols = {"SHFE.rb2701"};
        subscribe.klines  = {{"SHFE.rb2701", 60'000'000'000LL, 200}};
        subscribe.topics  = {"orders", "positions"};
        add_client_message(records, "ws.client.subscribe", "subscribe", subscribe);

        serve::WsUnsubscribe unsubscribe;
        unsubscribe.symbols = {"SHFE.rb2701"};
        unsubscribe.klines  = {{"SHFE.rb2701", 60'000'000'000LL, 200}};
        add_client_message(records, "ws.client.unsubscribe", "unsubscribe", unsubscribe);

        add_client_message(records, "ws.client.ping", "ping", serve::WsPing{});

        serve::WsWelcome welcome;
        welcome.encoding = "json";
        add_server_message(records, "ws.server.welcome", "welcome", welcome);

        serve::WsWelcome welcome_binary;
        welcome_binary.encoding = "msgpack";
        add_server_message(records, "ws.server.welcome.msgpack", "welcome", welcome_binary);

        serve::WsSubscribed subscribed;
        subscribed.symbols = {"SHFE.rb2701"};
        subscribed.klines  = {{"SHFE.rb2701", 60'000'000'000LL, 200}};
        subscribed.topics  = {"orders", "positions"};
        add_server_message(records, "ws.server.subscribed", "subscribed", subscribed);

        serve::WsUnsubscribed unsubscribed;
        unsubscribed.symbols = {"SHFE.rb2701"};
        unsubscribed.klines  = {{"SHFE.rb2701", 60'000'000'000LL, 200}};
        add_server_message(records, "ws.server.unsubscribed", "unsubscribed", unsubscribed);

        serve::WsSnapshot snapshot;
        snapshot.data = json{
            {"quotes",
             {{"SHFE.rb2701",
               {{"instrument_id", "SHFE.rb2701"},
                {"datetime", "2023-11-14 22:13:20.000000"},
                {"last_price", 3800.0},
                {"volume", 42}}}}},
            {"klines",
             {{"SHFE.rb2701",
               {{"60000000000",
                 {{"bars",
                   json::array({json{{"datetime", 1700000000000000000LL},
                                     {"open", 3800.0},
                                     {"high", 3805.0},
                                     {"low", 3795.0},
                                     {"close", 3802.0},
                                     {"volume", 100},
                                     {"open_oi", 10},
                                     {"close_oi", 12}}})}}}}}}},
            {"account", json{{"currency", "CNY"}, {"balance", 1000000.0}}},
            {"orders", json::object()},
            {"trades", json::object()},
            {"positions", json::object()},
        };
        add_server_message(records, "ws.server.snapshot", "snapshot", snapshot);

        serve::WsDiff diff;
        diff.seq          = 1;
        diff.timestamp_ns = 1700000000000000000LL;
        diff.data = json{{"quotes", {{"SHFE.rb2701", {{"last_price", 3800.5}, {"volume", 43}}}}}};
        add_server_message(records, "ws.server.diff", "diff", diff);

        add_server_message(records, "ws.server.pong", "pong", serve::WsPong{});

        serve::WsError ws_error;
        ws_error.error = "unknown op: nope";
        add_server_message(records, "ws.server.error", "error", ws_error);
        return true;
    } catch (const std::exception& e) {
        error = fmt::format("WS message capture failed: {}", e.what());
        return false;
    }
}

bool capture_ws_parse_errors(std::vector<json>& records, std::string& error) {
    struct Case {
        std::string id;
        bool        client;
        std::string input;
    };
    const std::vector<Case> cases = {
        {"ws.parse.invalid_json", true, "{"},
        {"ws.parse.client_array", true, "[]"},
        {"ws.parse.client_missing_op", true, "{}"},
        {"ws.parse.client_op_not_string", true, R"({"op":1})"},
        {"ws.parse.client_empty_op", true, R"({"op":""})"},
        {"ws.parse.client_unknown_op", true, R"({"op":"nope"})"},
        {"ws.parse.server_missing_type", false, "{}"},
        {"ws.parse.server_unknown_type", false, R"({"type":"nope"})"},
    };
    try {
        for (const auto& item : cases) {
            json record{
                {"case_id", item.id},
                {"kind", "ws_parse_error"},
                {"direction", item.client ? "client" : "server"},
                {"input", item.input},
                {"compare", "advisory"},
                {"volatile_paths", json::array()},
            };
            if (item.client) {
                auto parsed        = serve::parse_ws_client_message(item.input);
                record["accepted"] = parsed.has_value();
                if (!parsed) {
                    record["error"] = parsed.error().detail;
                }
            } else {
                auto parsed        = serve::parse_ws_server_message(item.input);
                record["accepted"] = parsed.has_value();
                if (!parsed) {
                    record["error"] = parsed.error().detail;
                }
            }
            records.push_back(std::move(record));
        }
        return true;
    } catch (const std::exception& e) {
        error = fmt::format("WS parse-error capture failed: {}", e.what());
        return false;
    }
}

bool capture_ws_live_quote_flow(std::vector<json>& records, std::string& error) {
    try {
        WsFixture         fixture;
        std::vector<json> messages;

        auto flow = [&]() -> asio::awaitable<void> {
            WsClient client(fixture.io);
            co_await client.connect("127.0.0.1", fixture.port, "/stream");

            add_live_message(messages, "server", "welcome", co_await client.read_json());

            co_await client.send_json(
                json{{"op", "subscribe"}, {"symbols", {"SHFE.rb2701"}}, {"topics", json::array()}});
            add_live_message(messages, "server", "subscribed", co_await client.read_json());
            add_live_message(messages, "server", "snapshot", co_await client.read_json());

            fixture.md->inject(quote_flow_diff());
            add_live_message(messages, "server", "diff", co_await client.read_json());

            co_await client.close();
        };

        if (!run_coroutine(fixture.io, flow, std::chrono::seconds(10), error)) {
            return false;
        }
        if (messages.size() != 4) {
            error = fmt::format("WS live flow expected 4 messages, got {}", messages.size());
            return false;
        }
        records.push_back(json{
            {"case_id", "ws.live.quote_flow"},
            {"kind", "ws_live"},
            {"flow", "subscribe_one_quote_then_inject_diff"},
            {"compare", "exact"},
            {"volatile_paths", json::array({"timestamp_ns"})},
            {"messages", std::move(messages)},
        });
        return true;
    } catch (const std::exception& e) {
        error = fmt::format("WS live capture failed: {}", e.what());
        return false;
    }
}

} // namespace capture
