#include "tqsdk/base/pch.h"

#include "tqsdk/adapters/tq/tq_md_gateway.h"

#include <boost/beast/ssl.hpp>
#include <boost/beast/websocket.hpp>
#include <boost/beast/websocket/ssl.hpp>

#include <fstream>

#include "support/test_helpers.h"

namespace tqsdk {
namespace {

namespace beast = boost::beast;
namespace ssl   = boost::asio::ssl;
namespace ws    = boost::beast::websocket;
using tcp       = boost::asio::ip::tcp;
using json      = nlohmann::json;

class CertFixture {
public:
    CertFixture() {
        root_ = std::filesystem::temp_directory_path() /
                fmt::format("tqsdk_md_history_{}_{}",
                            ::getpid(),
                            std::chrono::steady_clock::now().time_since_epoch().count());
        std::filesystem::create_directories(root_);
        std::ofstream(root_ / "server.ext") << "subjectAltName=DNS:localhost,IP:127.0.0.1\n"
                                               "extendedKeyUsage=serverAuth\n";
        ready_ = run("openssl req -x509 -newkey rsa:2048 -nodes -keyout ca.key -out ca.crt "
                     "-subj /CN=tqsdk-md-history-test-ca -days 1") &&
                 run("openssl req -newkey rsa:2048 -nodes -keyout server.key -out server.csr "
                     "-subj /CN=localhost") &&
                 run("openssl x509 -req -in server.csr -CA ca.crt -CAkey ca.key "
                     "-CAcreateserial -out server.crt -days 1 -sha256 -extfile server.ext");
    }
    ~CertFixture() {
        std::error_code ec;
        std::filesystem::remove_all(root_, ec);
    }
    bool                  ready() const { return ready_; }
    std::filesystem::path path(std::string_view name) const { return root_ / std::string(name); }

private:
    bool run(std::string command) {
        command = fmt::format("cd '{}' && {}", root_.string(), command);
        return std::system(command.c_str()) == 0;
    }
    std::filesystem::path root_;
    bool                  ready_ = false;
};

asio::awaitable<json> read_json(ws::stream<ssl::stream<tcp::socket>>& socket,
                                beast::flat_buffer&                   buffer) {
    buffer.consume(buffer.size());
    co_await socket.async_read(buffer, asio::use_awaitable);
    auto text = beast::buffers_to_string(buffer.data());
    co_return json::parse(text);
}

TEST(TqMdHistory, FetchesOlderWindowWithoutTouchingLiveChart) {
    CertFixture certs;
    if (!certs.ready()) {
        GTEST_SKIP() << "openssl CLI unavailable";
    }

    asio::io_context io;
    tcp::acceptor    acceptor(io, tcp::endpoint(asio::ip::make_address("127.0.0.1"), 0));
    const auto       port = acceptor.local_endpoint().port();

    ssl::context server_ctx(ssl::context::tls_server);
    server_ctx.use_certificate_chain_file(certs.path("server.crt").string());
    server_ctx.use_private_key_file(certs.path("server.key").string(), ssl::context::pem);

    int64_t saw_focus_datetime = 0;
    int     saw_focus_position = 0;
    int     saw_view_width     = 0;

    auto server = test::spawn_joined(io, [&]() -> asio::awaitable<void> {
        auto                     sock = co_await acceptor.async_accept(asio::use_awaitable);
        ssl::stream<tcp::socket> tls(std::move(sock), server_ctx);
        co_await tls.async_handshake(ssl::stream_base::server, asio::use_awaitable);
        ws::stream<ssl::stream<tcp::socket>> socket(std::move(tls));
        co_await socket.async_accept(asio::use_awaitable);

        beast::flat_buffer buffer;
        json               request  = co_await read_json(socket, buffer);
        const std::string  chart_id = request.value("chart_id", std::string{});
        saw_focus_datetime          = request.value("focus_datetime", int64_t{0});
        saw_focus_position          = request.value("focus_position", 0);
        saw_view_width              = request.value("view_width", 0);

        json data = json::object();
        for (int i = 1; i <= 200; ++i) {
            data[std::to_string(i)] = json{
                {"datetime", i},
                {"open", 100.0 + i},
                {"high", 101.0 + i},
                {"low", 99.0 + i},
                {"close", 100.5 + i},
                {"volume", 10},
                {"open_oi", 20},
                {"close_oi", 21},
            };
        }
        json frame{
            {"aid", "rtn_data"},
            {"data",
             json::array({json{
                 {"charts",
                  {{chart_id, json{{"state", json{{"ready", true}, {"more_data", false}}}}}}},
                 {"klines", {{"SHFE.rb2701", {{"60000000000", json{{"data", std::move(data)}}}}}}},
             }})},
        };
        const auto text = frame.dump();
        co_await socket.async_write(asio::buffer(text), asio::use_awaitable);

        // 客户端收到完整窗口后会自行关闭；短暂等待，避免测试协程早退出。
        asio::steady_timer timer(co_await asio::this_coro::executor);
        timer.expires_after(std::chrono::milliseconds(50));
        boost::system::error_code ec;
        co_await timer.async_wait(asio::redirect_error(asio::use_awaitable, ec));
    });

    KlineHistoryResult result;
    auto               client = test::spawn_joined(io, [&]() -> asio::awaitable<void> {
        TqMdGateway md(io.get_executor(),
                       "localhost",
                       std::to_string(port),
                       "/md",
                       certs.path("ca.crt").string());
        result = co_await md.fetch_kline_history("SHFE.rb2701", 60'000'000'000LL, 201, 2);
    });

    io.run();
    client.get();
    server.get();

    ASSERT_TRUE(result.has_value()) << result.error();
    EXPECT_EQ(saw_focus_datetime, 201);
    EXPECT_EQ(saw_focus_position, 200);
    EXPECT_EQ(saw_view_width, 200);
    ASSERT_EQ(result->bars.size(), 2u);
    EXPECT_EQ(result->bars[0].datetime, 199);
    EXPECT_EQ(result->bars[1].datetime, 200);
    EXPECT_TRUE(result->has_more) << "a full 200-bar window should allow another walk-back";
    EXPECT_EQ(result->source, "tq");
}

} // namespace
} // namespace tqsdk
