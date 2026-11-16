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

class CertFixture {
public:
    CertFixture() {
        root_ = std::filesystem::temp_directory_path() /
                fmt::format("tqsdk_md_reconnect_{}_{}",
                            ::getpid(),
                            std::chrono::steady_clock::now().time_since_epoch().count());
        std::filesystem::create_directories(root_);
        std::ofstream(root_ / "server.ext") << "subjectAltName=DNS:localhost,IP:127.0.0.1\n"
                                               "extendedKeyUsage=serverAuth\n";
        ready_ = run("openssl req -x509 -newkey rsa:2048 -nodes -keyout ca.key -out ca.crt "
                     "-subj /CN=tqsdk-md-test-ca -days 1") &&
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

TEST(TqMdReconnect, ReconnectsAfterServerClose) {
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

    std::atomic<int> accepted{0};
    auto             server = test::spawn_joined(io, [&]() -> asio::awaitable<void> {
        for (int attempt = 0; attempt < 2; ++attempt) {
            auto                     sock = co_await acceptor.async_accept(asio::use_awaitable);
            ssl::stream<tcp::socket> tls(std::move(sock), server_ctx);
            co_await tls.async_handshake(ssl::stream_base::server, asio::use_awaitable);
            ws::stream<ssl::stream<tcp::socket>> socket(std::move(tls));
            co_await socket.async_accept(asio::use_awaitable);
            ++accepted;
            beast::flat_buffer        buffer;
            boost::system::error_code ec;
            co_await socket.async_read(buffer, asio::redirect_error(asio::use_awaitable, ec));
            co_await socket.async_close(ws::close_reason(ws::close_code::normal),
                                        asio::redirect_error(asio::use_awaitable, ec));
        }
    });

    TqMdGateway md(
        io.get_executor(), "localhost", std::to_string(port), "/md", certs.path("ca.crt").string());
    auto run = test::spawn_joined(io, [&]() -> asio::awaitable<void> {
        co_await md.start();
        co_await md.subscribe({"SHFE.rb2610"});
        asio::steady_timer timer(io);
        timer.expires_after(std::chrono::seconds(4));
        boost::system::error_code ec;
        co_await timer.async_wait(asio::redirect_error(asio::use_awaitable, ec));
        co_await md.stop();
    });

    io.run();
    run.get();
    server.get();
    EXPECT_GE(accepted.load(), 2);
}

} // namespace
} // namespace tqsdk
