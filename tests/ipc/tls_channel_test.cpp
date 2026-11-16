#include "tqsdk/base/pch.h"

#include <fstream>

#include "tqsdk/ipc/tls_channel.h"

#include "support/test_helpers.h"

namespace tqsdk {
namespace ipc {
namespace {

class TlsFixture {
public:
    TlsFixture() {
        root_ = std::filesystem::temp_directory_path() /
                fmt::format("tqsdk_tls_test_{}_{}",
                            ::getpid(),
                            std::chrono::steady_clock::now().time_since_epoch().count());
        std::filesystem::create_directories(root_);
        ready_ = generate();
    }

    ~TlsFixture() {
        std::error_code ec;
        std::filesystem::remove_all(root_, ec);
    }

    bool                  ready() const { return ready_; }
    std::filesystem::path path(std::string_view name) const { return root_ / std::string(name); }

    TlsOptions server_options(std::string min_version = "1.3") const {
        TlsOptions options;
        options.ca_file             = path("ca.crt").string();
        options.cert_file           = path("server.crt").string();
        options.key_file            = path("server.key").string();
        options.server_name         = "localhost";
        options.min_version         = std::move(min_version);
        options.verify_peer         = true;
        options.require_client_cert = true;
        return options;
    }

    TlsOptions client_options(std::string min_version = "1.3") const {
        TlsOptions options;
        options.ca_file             = path("ca.crt").string();
        options.cert_file           = path("client.crt").string();
        options.key_file            = path("client.key").string();
        options.server_name         = "localhost";
        options.min_version         = std::move(min_version);
        options.verify_peer         = true;
        options.require_client_cert = false;
        return options;
    }

    TlsOptions client_options_without_cert() const {
        auto options = client_options();
        options.cert_file.clear();
        options.key_file.clear();
        return options;
    }

private:
    bool run(const std::string& command) const { return std::system(command.c_str()) == 0; }

    bool generate() const {
        const auto ca_key  = path("ca.key");
        const auto ca_crt  = path("ca.crt");
        const auto srv_key = path("server.key");
        const auto srv_csr = path("server.csr");
        const auto srv_crt = path("server.crt");
        const auto cli_key = path("client.key");
        const auto cli_csr = path("client.csr");
        const auto cli_crt = path("client.crt");
        const auto srv_ext = path("server.ext");
        const auto cli_ext = path("client.ext");

        {
            std::ofstream out(srv_ext);
            out << "subjectAltName=DNS:localhost,IP:127.0.0.1\n"
                   "extendedKeyUsage=serverAuth\n";
        }
        {
            std::ofstream out(cli_ext);
            out << "extendedKeyUsage=clientAuth\n";
        }

        return run(fmt::format("openssl req -x509 -newkey rsa:2048 -nodes -keyout '{}' -out '{}' "
                               "-subj /CN=tqsdk-test-ca -days 1 >/dev/null 2>&1",
                               ca_key.string(),
                               ca_crt.string())) &&
               run(fmt::format("openssl req -newkey rsa:2048 -nodes -keyout '{}' -out '{}' "
                               "-subj /CN=localhost >/dev/null 2>&1",
                               srv_key.string(),
                               srv_csr.string())) &&
               run(fmt::format("openssl x509 -req -in '{}' -CA '{}' -CAkey '{}' -CAcreateserial "
                               "-out '{}' -days 1 -sha256 -extfile '{}' >/dev/null 2>&1",
                               srv_csr.string(),
                               ca_crt.string(),
                               ca_key.string(),
                               srv_crt.string(),
                               srv_ext.string())) &&
               run(fmt::format("openssl req -newkey rsa:2048 -nodes -keyout '{}' -out '{}' "
                               "-subj /CN=node-a >/dev/null 2>&1",
                               cli_key.string(),
                               cli_csr.string())) &&
               run(fmt::format("openssl x509 -req -in '{}' -CA '{}' -CAkey '{}' -CAcreateserial "
                               "-out '{}' -days 1 -sha256 -extfile '{}' >/dev/null 2>&1",
                               cli_csr.string(),
                               ca_crt.string(),
                               ca_key.string(),
                               cli_crt.string(),
                               cli_ext.string()));
    }

    std::filesystem::path root_;
    bool                  ready_ = false;
};

TEST(TlsChannelTest, MutualTlsFrameRoundtrip) {
    TlsFixture fixture;
    if (!fixture.ready()) {
        GTEST_SKIP() << "openssl CLI unavailable for test certificates";
    }

    asio::io_context        io;
    asio::ip::tcp::acceptor acceptor(
        io, asio::ip::tcp::endpoint(asio::ip::make_address("127.0.0.1"), 0));
    const auto port = acceptor.local_endpoint().port();

    bool server_ok = false;
    bool client_ok = false;

    auto server = test::spawn_joined(io, [&]() -> asio::awaitable<void> {
        auto sock = co_await acceptor.async_accept(asio::use_awaitable);
        auto tls  = co_await TlsChannel::accept(std::move(sock), fixture.server_options());
        if (!tls) {
            throw std::runtime_error(tls.error().detail);
        }
        auto frame = co_await (*tls)->async_recv();
        if (!frame) {
            throw std::runtime_error("server recv failed");
        }
        if (!frame->has_value() || (*frame)->type != FrameType::Hello ||
            (*frame)->encoding != FrameEncoding::MessagePack ||
            (*frame)->payload.size() != 256 * 1024) {
            throw std::runtime_error("server got unexpected frame");
        }
        std::vector<uint8_t> payload(256 * 1024, 0x5a);
        auto                 sent = co_await (*tls)->async_send(
            FrameType::HelloAck, FrameEncoding::MessagePack, ConstSlice{payload});
        if (!sent) {
            throw std::runtime_error(sent.error().detail);
        }
        server_ok = true;
    });

    auto client = test::spawn_joined(io, [&]() -> asio::awaitable<void> {
        auto tls = co_await TlsChannel::connect(io, "127.0.0.1", port, fixture.client_options());
        if (!tls) {
            throw std::runtime_error(tls.error().detail);
        }
        std::vector<uint8_t> payload(256 * 1024, 0x5a);
        auto                 sent = co_await (*tls)->async_send(
            FrameType::Hello, FrameEncoding::MessagePack, ConstSlice{payload});
        if (!sent) {
            throw std::runtime_error(sent.error().detail);
        }
        auto frame = co_await (*tls)->async_recv();
        if (!frame || !frame->has_value() || (*frame)->type != FrameType::HelloAck ||
            (*frame)->encoding != FrameEncoding::MessagePack) {
            throw std::runtime_error("client got unexpected frame");
        }
        client_ok = true;
        (*tls)->close();
    });

    test::wait_all(io, std::chrono::seconds(8), server, client);
    server.get();
    client.get();
    EXPECT_TRUE(server_ok);
    EXPECT_TRUE(client_ok);
}

TEST(TlsChannelTest, RejectsClientWithoutCertificate) {
    TlsFixture fixture;
    if (!fixture.ready()) {
        GTEST_SKIP() << "openssl CLI unavailable for test certificates";
    }

    asio::io_context        io;
    asio::ip::tcp::acceptor acceptor(
        io, asio::ip::tcp::endpoint(asio::ip::make_address("127.0.0.1"), 0));
    const auto port = acceptor.local_endpoint().port();

    bool server_rejected = false;
    bool client_rejected = false;
    auto server          = test::spawn_joined(io, [&]() -> asio::awaitable<void> {
        auto sock       = co_await acceptor.async_accept(asio::use_awaitable);
        auto tls        = co_await TlsChannel::accept(std::move(sock), fixture.server_options());
        server_rejected = !tls;
        if (tls) {
            (*tls)->close();
        }
    });
    auto client          = test::spawn_joined(io, [&]() -> asio::awaitable<void> {
        auto tls = co_await TlsChannel::connect(
            io, "127.0.0.1", port, fixture.client_options_without_cert());
        client_rejected = !tls;
        if (tls) {
            // TLS 1.3 的服务端客户端证书拒绝可能以警报形式异步到达；只有真正
            // 能继续收发帧才算认证通过。
            std::array<uint8_t, 1> payload{0x01};
            auto                   sent = co_await (*tls)->async_send(
                FrameType::Heartbeat, FrameEncoding::MessagePack, ConstSlice{payload});
            if (!sent) {
                client_rejected = true;
            } else {
                auto frame      = co_await (*tls)->async_recv();
                client_rejected = !frame || !frame->has_value();
            }
            (*tls)->close();
        }
    });
    test::wait_all(io, std::chrono::seconds(8), server, client);
    server.get();
    client.get();
    EXPECT_TRUE(server_rejected);
    EXPECT_TRUE(client_rejected);
}

} // namespace
} // namespace ipc

namespace ipc {
namespace {

TEST(TlsChannelTest, RejectsWrongServerName) {
    TlsFixture fixture;
    if (!fixture.ready()) {
        GTEST_SKIP() << "openssl CLI unavailable for test certificates";
    }

    asio::io_context        io;
    asio::ip::tcp::acceptor acceptor(
        io, asio::ip::tcp::endpoint(asio::ip::make_address("127.0.0.1"), 0));
    const auto port            = acceptor.local_endpoint().port();
    bool       server_rejected = false;
    bool       client_rejected = false;

    auto server = test::spawn_joined(io, [&]() -> asio::awaitable<void> {
        auto sock       = co_await acceptor.async_accept(asio::use_awaitable);
        auto tls        = co_await TlsChannel::accept(std::move(sock), fixture.server_options());
        server_rejected = !tls;
        if (tls) {
            (*tls)->close();
        }
    });
    auto client = test::spawn_joined(io, [&]() -> asio::awaitable<void> {
        auto options        = fixture.client_options();
        options.server_name = "wrong.example";
        auto tls            = co_await TlsChannel::connect(io, "127.0.0.1", port, options);
        client_rejected     = !tls;
        if (tls) {
            (*tls)->close();
        }
    });
    test::wait_all(io, std::chrono::seconds(8), server, client);
    server.get();
    client.get();
    EXPECT_TRUE(server_rejected);
    EXPECT_TRUE(client_rejected);
}

TEST(TlsChannelTest, MissingCertificateFilesFailBeforeConnect) {
    TlsFixture fixture;
    if (!fixture.ready()) {
        GTEST_SKIP() << "openssl CLI unavailable for test certificates";
    }
    asio::io_context io;
    TlsOptions       options = fixture.client_options();
    options.cert_file        = "/tmp/tqsdk-missing-cert.pem";
    options.key_file         = "/tmp/tqsdk-missing-key.pem";

    bool failed = false;
    test::run_coro(io, [&]() -> asio::awaitable<void> {
        auto tls = co_await TlsChannel::connect(io, "127.0.0.1", 1, options);
        failed   = !tls;
    }());
    EXPECT_TRUE(failed);
}

TEST(TlsChannelTest, SupportsTls12) {
    TlsFixture fixture;
    if (!fixture.ready()) {
        GTEST_SKIP() << "openssl CLI unavailable for test certificates";
    }
    asio::io_context        io;
    asio::ip::tcp::acceptor acceptor(
        io, asio::ip::tcp::endpoint(asio::ip::make_address("127.0.0.1"), 0));
    const auto port      = acceptor.local_endpoint().port();
    bool       server_ok = false;
    bool       client_ok = false;

    auto server = test::spawn_joined(io, [&]() -> asio::awaitable<void> {
        auto sock = co_await acceptor.async_accept(asio::use_awaitable);
        auto tls  = co_await TlsChannel::accept(std::move(sock), fixture.server_options("1.2"));
        if (!tls) {
            throw std::runtime_error(tls.error().detail);
        }
        server_ok = true;
        (*tls)->close();
    });
    auto client = test::spawn_joined(io, [&]() -> asio::awaitable<void> {
        auto tls =
            co_await TlsChannel::connect(io, "127.0.0.1", port, fixture.client_options("1.2"));
        client_ok = tls.has_value();
        if (tls) {
            (*tls)->close();
        }
    });
    test::wait_all(io, std::chrono::seconds(8), server, client);
    server.get();
    client.get();
    EXPECT_TRUE(server_ok);
    EXPECT_TRUE(client_ok);
}

TEST(TlsChannelTest, HandshakeTimeout) {
    TlsFixture fixture;
    if (!fixture.ready()) {
        GTEST_SKIP() << "openssl CLI unavailable for test certificates";
    }
    asio::io_context        io;
    asio::ip::tcp::acceptor acceptor(
        io, asio::ip::tcp::endpoint(asio::ip::make_address("127.0.0.1"), 0));
    const auto port      = acceptor.local_endpoint().port();
    auto       server    = test::spawn_joined(io, [&]() -> asio::awaitable<void> {
        auto sock = co_await acceptor.async_accept(asio::use_awaitable);
        // Deliberately do not speak TLS; the client must time out.
        asio::steady_timer hold(io);
        hold.expires_after(std::chrono::milliseconds(500));
        boost::system::error_code ec;
        co_await hold.async_wait(asio::redirect_error(asio::use_awaitable, ec));
        boost::system::error_code ignored;
        sock.close(ignored);
    });
    bool       timed_out = false;
    auto       client    = test::spawn_joined(io, [&]() -> asio::awaitable<void> {
        auto options              = fixture.client_options();
        options.handshake_timeout = std::chrono::milliseconds(80);
        auto tls                  = co_await TlsChannel::connect(io, "127.0.0.1", port, options);
        timed_out                 = !tls;
    });
    test::wait_all(io, std::chrono::seconds(2), server, client);
    server.get();
    client.get();
    EXPECT_TRUE(timed_out);
}

} // namespace
} // namespace ipc

} // namespace tqsdk
