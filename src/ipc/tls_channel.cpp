#include "tqsdk/ipc/tls_channel.h"
#include "tqsdk/base/util/metrics.h"

#include <openssl/ssl.h>

#include <boost/asio/experimental/awaitable_operators.hpp>

namespace tqsdk {
namespace ipc {

using namespace boost::asio::experimental::awaitable_operators;

namespace {

template <typename Stream>
asio::awaitable<std::expected<void, std::string>>
handshake_with_timeout(Stream&                                stream,
                       asio::ssl::stream_base::handshake_type type,
                       std::chrono::milliseconds              timeout) {
    auto handshake = [&stream, type]() -> asio::awaitable<std::string> {
        boost::system::error_code ec;
        co_await stream.async_handshake(type, asio::redirect_error(asio::use_awaitable, ec));
        co_return ec ? ec.message() : std::string{};
    };
    auto timeout_wait = [&stream, timeout]() -> asio::awaitable<std::monostate> {
        asio::steady_timer timer(stream.get_executor());
        timer.expires_after(timeout);
        boost::system::error_code ec;
        co_await timer.async_wait(asio::redirect_error(asio::use_awaitable, ec));
        co_return std::monostate{};
    };
    auto result = co_await (handshake() || timeout_wait());
    if (std::holds_alternative<std::monostate>(result)) {
        boost::system::error_code ec;
        stream.next_layer().close(ec);
        co_return std::unexpected(std::string("TLS handshake timeout"));
    }
    auto error = std::get<std::string>(result);
    if (!error.empty()) {
        co_return std::unexpected(std::move(error));
    }
    co_return std::expected<void, std::string>{};
}

std::expected<std::shared_ptr<asio::ssl::context>, std::string>
make_context(asio::ssl::context::method method, const TlsOptions& options, bool server) {
    try {
        auto context = std::make_shared<asio::ssl::context>(method);
        int  version = TLS1_3_VERSION;
        if (options.min_version == "1.2") {
            version = TLS1_2_VERSION;
        } else if (options.min_version != "1.3" && !options.min_version.empty()) {
            return std::unexpected(
                fmt::format("unsupported TLS min_version '{}'", options.min_version));
        }
        if (SSL_CTX_set_min_proto_version(context->native_handle(), version) != 1) {
            return std::unexpected("failed to set TLS minimum protocol version");
        }

        if (options.verify_peer || options.require_client_cert) {
            if (options.ca_file.empty()) {
                return std::unexpected("TLS ca_file is required when peer verification is enabled");
            }
            context->load_verify_file(options.ca_file);
        }

        if (options.verify_peer) {
            context->set_verify_mode(static_cast<asio::ssl::verify_mode>(
                server && options.require_client_cert
                    ? static_cast<asio::ssl::verify_mode>(
                          static_cast<unsigned>(asio::ssl::verify_peer) |
                          static_cast<unsigned>(asio::ssl::verify_fail_if_no_peer_cert))
                    : asio::ssl::verify_peer));
        } else {
            context->set_verify_mode(asio::ssl::verify_none);
        }

        if (!options.cert_file.empty() || !options.key_file.empty()) {
            if (options.cert_file.empty() || options.key_file.empty()) {
                return std::unexpected("TLS cert_file and key_file must be set together");
            }
            context->use_certificate_chain_file(options.cert_file);
            context->use_private_key_file(options.key_file, asio::ssl::context::pem);
        }
        return context;
    } catch (const std::exception& e) {
        return std::unexpected(fmt::format("TLS context setup failed: {}", e.what()));
    }
}

} // namespace

asio::awaitable<IpcResult<std::unique_ptr<TlsChannel>>> TlsChannel::connect(asio::io_context&  io,
                                                                            const std::string& host,
                                                                            uint16_t           port,
                                                                            TlsOptions options) {
    auto context_result = make_context(asio::ssl::context::tls_client, options, false);
    if (!context_result) {
        co_return std::unexpected(IpcFailure{IpcErrorCode::handshake, context_result.error()});
    }
    auto context = std::move(*context_result);

    try {
        asio::ip::tcp::resolver   resolver(io);
        boost::system::error_code ec;
        auto                      results = co_await resolver.async_resolve(
            host, std::to_string(port), asio::redirect_error(asio::use_awaitable, ec));
        if (ec) {
            co_return std::unexpected(IpcFailure{
                IpcErrorCode::connect, fmt::format("resolve {}: {}", host, ec.message())});
        }

        asio::ip::tcp::socket socket(io);
        co_await asio::async_connect(
            socket, results, asio::redirect_error(asio::use_awaitable, ec));
        if (ec) {
            co_return std::unexpected(IpcFailure{
                IpcErrorCode::connect, fmt::format("connect {}:{}: {}", host, port, ec.message())});
        }

        SslStream  stream(std::move(socket), *context);
        const auto server_name = options.server_name.empty() ? host : options.server_name;
        if (SSL_set_tlsext_host_name(stream.native_handle(), server_name.c_str()) != 1) {
            co_return std::unexpected(IpcFailure{IpcErrorCode::handshake, "failed to set TLS SNI"});
        }
        if (options.verify_peer) {
            if (SSL_set1_host(stream.native_handle(), server_name.c_str()) != 1) {
                co_return std::unexpected(
                    IpcFailure{IpcErrorCode::handshake, "failed to set TLS hostname verification"});
            }
        }

        auto handshake = co_await handshake_with_timeout(
            stream, asio::ssl::stream_base::client, options.handshake_timeout);
        if (!handshake) {
            co_return std::unexpected(
                IpcFailure{IpcErrorCode::handshake,
                           fmt::format("TLS client handshake: {}", handshake.error())});
        }
        co_return std::unique_ptr<TlsChannel>(
            new TlsChannel(std::move(stream), std::move(context)));
    } catch (const std::exception& e) {
        co_return std::unexpected(
            IpcFailure{IpcErrorCode::connect, fmt::format("TLS connect failed: {}", e.what())});
    }
}

asio::awaitable<IpcResult<std::unique_ptr<TlsChannel>>>
TlsChannel::accept(asio::ip::tcp::socket socket, TlsOptions options) {
    auto context_result = make_context(asio::ssl::context::tls_server, options, true);
    if (!context_result) {
        co_return std::unexpected(IpcFailure{IpcErrorCode::handshake, context_result.error()});
    }
    auto context = std::move(*context_result);

    try {
        SslStream stream(std::move(socket), *context);
        auto      handshake = co_await handshake_with_timeout(
            stream, asio::ssl::stream_base::server, options.handshake_timeout);
        if (!handshake) {
            co_return std::unexpected(
                IpcFailure{IpcErrorCode::handshake,
                           fmt::format("TLS server handshake: {}", handshake.error())});
        }
        co_return std::unique_ptr<TlsChannel>(
            new TlsChannel(std::move(stream), std::move(context)));
    } catch (const std::exception& e) {
        co_return std::unexpected(
            IpcFailure{IpcErrorCode::handshake, fmt::format("TLS accept failed: {}", e.what())});
    }
}

} // namespace ipc
} // namespace tqsdk
