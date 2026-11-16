#pragma once

#include "tqsdk/base/pch.h"

#include "ipc_channle.h"
#include "stream_channel.h"

#include <boost/asio/ssl.hpp>

namespace tqsdk {
namespace ipc {

/// TLS 通道参数。证书身份按角色拆分，避免 gw/node 共享同一个私钥。
struct TlsOptions {
    std::string               ca_file;
    std::string               cert_file;
    std::string               key_file;
    std::string               server_name;
    std::string               min_version         = "1.3";
    bool                      verify_peer         = true;
    bool                      require_client_cert = true;
    std::chrono::milliseconds handshake_timeout{5000};
};

/// TCP + TLS/mTLS IPC 通道。frame 协议仍由 StreamChannel 统一实现。
class TlsChannel final
    : public StreamChannel<boost::asio::ssl::stream<boost::asio::ip::tcp::socket>> {
public:
    using SslStream = boost::asio::ssl::stream<boost::asio::ip::tcp::socket>;

    /// 建连并完成 TLS 客户端握手。
    static asio::awaitable<IpcResult<std::unique_ptr<TlsChannel>>>
    connect(asio::io_context& io, const std::string& host, uint16_t port, TlsOptions options);

    /// 接管已 accept 的 TCP socket 并完成 TLS 服务端握手。
    static asio::awaitable<IpcResult<std::unique_ptr<TlsChannel>>>
    accept(asio::ip::tcp::socket socket, TlsOptions options);

    void close() noexcept override {
        boost::system::error_code ec;
        sock_.next_layer().close(ec); // NOLINT(bugprone-unused-return-value)
    }

private:
    TlsChannel(SslStream stream, std::shared_ptr<asio::ssl::context> context)
        : StreamChannel(std::move(stream)),
          context_(std::move(context)) {}

    std::shared_ptr<asio::ssl::context> context_;
};

} // namespace ipc
} // namespace tqsdk
