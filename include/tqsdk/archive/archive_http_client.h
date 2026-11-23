#pragma once

#include "tqsdk/base/pch.h"

#include <boost/asio/io_context.hpp>
#include <boost/asio/ip/tcp.hpp>
#include <boost/beast/core.hpp>
#include <boost/beast/http.hpp>

#include <map>

namespace tqsdk::archive {

namespace asio  = boost::asio;
namespace beast = boost::beast;
namespace http  = beast::http;

/// archive HTTP JSON 客户端。CLI、HistoryProvider、TickSink 共用，统一 endpoint
/// 解析、Bearer token、超时和错误响应。
class ArchiveHttpClient {
public:
    struct Response {
        int         status = 0;
        std::string body;
        std::string error;

        bool ok() const { return status >= 200 && status < 300; }
    };

    explicit ArchiveHttpClient(std::string endpoint, std::string token = {}, int timeout_s = 10)
        : endpoint_(std::move(endpoint)),
          token_(std::move(token)),
          timeout_s_(std::max(1, timeout_s)) {
        parse_endpoint();
    }

    Response get(const std::string& target, std::map<std::string, std::string> headers = {}) const {
        return request(http::verb::get, target, {}, std::move(headers));
    }

    Response post(const std::string&                 target,
                  const std::string&                 body,
                  std::map<std::string, std::string> headers = {}) const {
        return request(http::verb::post, target, body, std::move(headers));
    }

    Response request(http::verb                         method,
                     const std::string&                 target,
                     const std::string&                 body,
                     std::map<std::string, std::string> headers = {}) const {
        try {
            asio::io_context        io;
            asio::ip::tcp::resolver resolver(io);
            const auto              results = resolver.resolve(host_, port_);
            beast::tcp_stream       stream(io);
            stream.expires_after(std::chrono::seconds(timeout_s_));
            stream.connect(results);

            std::string path = base_path_;
            if (path == "/") {
                path.clear();
            }
            while (!path.empty() && path.back() == '/') {
                path.pop_back();
            }
            path += target;

            http::request<http::string_body> request{method, path, 11};
            request.set(http::field::host, host_);
            request.set(http::field::accept, "application/json");
            if (!token_.empty()) {
                request.set(http::field::authorization, "Bearer " + token_);
            }
            for (const auto& [key, value] : headers) {
                request.set(key, value);
            }
            if (!body.empty()) {
                request.set(http::field::content_type, "application/json");
                request.body() = body;
                request.prepare_payload();
            }
            http::write(stream, request);

            beast::flat_buffer                buffer;
            http::response<http::string_body> response;
            http::read(stream, buffer, response);
            boost::system::error_code ec;
            stream.socket().shutdown(asio::ip::tcp::socket::shutdown_both, ec);
            return Response{static_cast<int>(response.result_int()), response.body(), {}};
        } catch (const std::exception& e) {
            return Response{0, {}, e.what()};
        }
    }

    const std::string& endpoint() const { return endpoint_; }

private:
    void parse_endpoint() {
        std::string_view           view   = endpoint_;
        constexpr std::string_view prefix = "http://";
        if (view.starts_with(prefix)) {
            view.remove_prefix(prefix.size());
        }
        const auto slash     = view.find('/');
        const auto authority = view.substr(0, slash);
        if (slash != std::string_view::npos) {
            base_path_ = std::string(view.substr(slash));
        }
        const auto colon = authority.rfind(':');
        if (colon != std::string_view::npos) {
            host_ = std::string(authority.substr(0, colon));
            port_ = std::string(authority.substr(colon + 1));
        } else if (!authority.empty()) {
            host_ = std::string(authority);
        }
    }

    std::string endpoint_;
    std::string token_;
    int         timeout_s_;
    std::string host_ = "127.0.0.1";
    std::string port_ = "80";
    std::string base_path_;
};

} // namespace tqsdk::archive
