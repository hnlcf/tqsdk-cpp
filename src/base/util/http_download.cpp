#include "tqsdk/base/util/http_download.h"

#include <boost/asio/ip/tcp.hpp>
#include <boost/asio/ssl.hpp>
#include <boost/beast/core.hpp>
#include <boost/beast/http.hpp>
#include <boost/beast/ssl.hpp>

#include <zlib.h>

namespace tqsdk::util {

namespace asio  = boost::asio;
namespace beast = boost::beast;
namespace http  = boost::beast::http;

namespace {

struct UrlParts {
    bool        tls = true;
    std::string host;
    std::string port;
    std::string target;
};

HttpResult<UrlParts> parse_url(std::string_view url) noexcept {
    UrlParts out;
    if (url.starts_with("https://")) {
        out.tls  = true;
        out.port = "443";
        url.remove_prefix(8);
    } else if (url.starts_with("http://")) {
        out.tls  = false;
        out.port = "80";
        url.remove_prefix(7);
    } else {
        return std::unexpected(HttpError{
            HttpErrorCode::invalid_url,
            0,
            fmt::format("unsupported URL scheme: {}", url),
        });
    }

    const auto slash     = url.find('/');
    auto       host_port = url.substr(0, slash);
    out.target           = slash == std::string_view::npos ? "/" : std::string{url.substr(slash)};
    if (const auto colon = host_port.rfind(':'); colon != std::string_view::npos) {
        out.host = std::string{host_port.substr(0, colon)};
        out.port = std::string{host_port.substr(colon + 1)};
    } else {
        out.host = std::string{host_port};
    }
    if (out.host.empty() || out.port.empty()) {
        return std::unexpected(HttpError{
            HttpErrorCode::invalid_url,
            0,
            fmt::format("invalid URL host/port: {}", url),
        });
    }
    return out;
}

constexpr std::size_t kMaxDecompressedBody = 512ull * 1024 * 1024;

HttpResult<std::string> decompress_gzip(std::string_view compressed) noexcept {
    if (compressed.empty()) {
        return std::unexpected(HttpError{HttpErrorCode::read, 0, "gzip response body is empty"});
    }
    if (compressed.size() > std::numeric_limits<uInt>::max()) {
        return std::unexpected(HttpError{
            HttpErrorCode::response_too_large,
            0,
            fmt::format("gzip response body too large: {} bytes", compressed.size()),
        });
    }

    z_stream  stream{};
    const int init_result = inflateInit2(&stream, 16 + MAX_WBITS);
    if (init_result != Z_OK) {
        return std::unexpected(HttpError{
            HttpErrorCode::read,
            init_result,
            fmt::format("inflateInit2 failed: {}", init_result),
        });
    }
    struct InflateGuard {
        z_stream* stream;
        ~InflateGuard() { inflateEnd(stream); }
    } guard{&stream};

    stream.next_in  = reinterpret_cast<Bytef*>(const_cast<char*>(compressed.data()));
    stream.avail_in = static_cast<uInt>(compressed.size());

    std::string out;
    out.reserve(std::min<std::size_t>(compressed.size() * 4, 64ull * 1024 * 1024));
    std::array<char, 64 * 1024> chunk{};
    while (true) {
        stream.next_out           = reinterpret_cast<Bytef*>(chunk.data());
        stream.avail_out          = static_cast<uInt>(chunk.size());
        const int  inflate_result = inflate(&stream, Z_NO_FLUSH);
        const auto produced       = static_cast<std::size_t>(chunk.size() - stream.avail_out);
        if (out.size() + produced > kMaxDecompressedBody) {
            return std::unexpected(HttpError{
                HttpErrorCode::response_too_large,
                0,
                fmt::format("decompressed response exceeds {} bytes", kMaxDecompressedBody),
            });
        }
        out.append(chunk.data(), produced);

        if (inflate_result == Z_STREAM_END) {
            break;
        }
        if (inflate_result != Z_OK) {
            return std::unexpected(HttpError{
                HttpErrorCode::read,
                inflate_result,
                fmt::format("inflate failed: {}", inflate_result),
            });
        }
        if (produced == 0 && stream.avail_in == 0) {
            return std::unexpected(
                HttpError{HttpErrorCode::read, 0, "truncated gzip response body"});
        }
    }
    return out;
}

std::string lower_ascii(std::string value) {
    std::transform(value.begin(), value.end(), value.begin(), [](unsigned char c) {
        return static_cast<char>(std::tolower(c));
    });
    return value;
}

HttpResult<std::string> request_http(std::string_view          url,
                                     http::verb                method,
                                     std::string_view          user_agent,
                                     std::chrono::milliseconds timeout,
                                     std::string_view          body,
                                     std::string_view          content_type,
                                     const HttpHeaders&        headers) noexcept {
    const auto parsed_result = parse_url(url);
    if (!parsed_result) {
        return std::unexpected(parsed_result.error());
    }
    const auto& parsed = *parsed_result;

    try {
        asio::io_context                 io;
        asio::ip::tcp::resolver          resolver(io);
        const auto                       endpoints = resolver.resolve(parsed.host, parsed.port);
        http::request<http::string_body> req{method, parsed.target, 11};
        req.set(http::field::host, parsed.host);
        req.set(http::field::user_agent, user_agent);
        req.set(http::field::accept, "application/json");
        // symbol.json/latest.json 很大，服务端只有看到该 header 才返回 gzip；
        // 下面的响应处理会透明解压，调用方拿到的仍是普通 JSON。
        req.set(http::field::accept_encoding, "gzip");
        if (!body.empty()) {
            req.set(http::field::content_type, content_type);
            req.body() = std::string{body};
        }
        req.prepare_payload();
        for (const auto& [key, value] : headers) {
            if (!key.empty()) {
                req.set(key, value);
            }
        }

        beast::flat_buffer                       buffer;
        http::response<http::string_body>        res;
        http::response_parser<http::string_body> parser;
        // 合约目录 symbol.json 可能超过 10MB，latest.json 更大；Beast 默认
        // body limit 会提前截断并留下无法解析的文件。该下载器只用于低频刷新。
        parser.body_limit(512ull * 1024 * 1024);

        if (parsed.tls) {
            asio::ssl::context ctx{asio::ssl::context::tls_client};
            ctx.set_default_verify_paths();
            beast::ssl_stream<beast::tcp_stream> stream(io, ctx);
            stream.set_verify_mode(asio::ssl::verify_peer);
            stream.set_verify_callback(asio::ssl::host_name_verification(parsed.host));
            if (!SSL_set_tlsext_host_name(stream.native_handle(), parsed.host.c_str())) {
                return std::unexpected(HttpError{
                    HttpErrorCode::tls,
                    0,
                    "SSL_set_tlsext_host_name failed",
                });
            }
            beast::get_lowest_layer(stream).expires_after(timeout);
            beast::get_lowest_layer(stream).connect(endpoints);
            stream.handshake(asio::ssl::stream_base::client);
            http::write(stream, req);
            http::read(stream, buffer, parser);
            res = parser.release();
            // 不等待 TLS close_notify：部分 CDN 会保持长连接，sync shutdown 可能阻塞
            // 后台刷新线程。socket 析构时会关闭连接。
        } else {
            beast::tcp_stream stream(io);
            stream.expires_after(timeout);
            stream.connect(endpoints);
            http::write(stream, req);
            http::read(stream, buffer, parser);
            res = parser.release();
        }

        if (res.result() != http::status::ok) {
            return std::unexpected(HttpError{
                HttpErrorCode::http_status,
                static_cast<int>(res.result_int()),
                fmt::format("URL returned HTTP {}", res.result_int()),
            });
        }

        const auto content_encoding = res[http::field::content_encoding];
        if (content_encoding.empty()) {
            return std::move(res.body());
        }
        const auto encoding = lower_ascii(std::string(content_encoding));
        if (encoding != "gzip" && encoding != "x-gzip") {
            return std::unexpected(HttpError{
                HttpErrorCode::read,
                0,
                fmt::format("unsupported Content-Encoding: {}", content_encoding),
            });
        }
        auto decompressed = decompress_gzip(res.body());
        if (!decompressed) {
            return std::unexpected(decompressed.error());
        }
        return std::move(*decompressed);
    } catch (const boost::system::system_error& e) {
        return std::unexpected(HttpError{
            HttpErrorCode::read,
            static_cast<int>(e.code().value()),
            fmt::format("network error: {}", e.what()),
        });
    } catch (const boost::system::error_code& e) {
        return std::unexpected(HttpError{
            HttpErrorCode::read,
            static_cast<int>(e.value()),
            fmt::format("network error: {}", e.message()),
        });
    } catch (const std::exception& e) {
        return std::unexpected(HttpError{
            HttpErrorCode::unknown,
            0,
            fmt::format("HTTP request failed: {}", e.what()),
        });
    } catch (...) {
        return std::unexpected(HttpError{
            HttpErrorCode::unknown,
            0,
            "HTTP request failed: unknown error",
        });
    }
}

} // namespace

HttpResult<std::string> http_get(std::string_view          url,
                                 std::string_view          user_agent,
                                 std::chrono::milliseconds timeout,
                                 const HttpHeaders&        headers) noexcept {
    return request_http(url, http::verb::get, user_agent, timeout, {}, "application/json", headers);
}

HttpResult<std::string> http_put(std::string_view          url,
                                 std::string_view          body,
                                 std::string_view          user_agent,
                                 std::chrono::milliseconds timeout,
                                 const HttpHeaders&        headers) noexcept {
    return request_http(
        url, http::verb::put, user_agent, timeout, body, "application/json", headers);
}

HttpResult<std::string> http_post_form(std::string_view          url,
                                       std::string_view          body,
                                       std::string_view          user_agent,
                                       std::chrono::milliseconds timeout,
                                       const HttpHeaders&        headers) noexcept {
    return request_http(url,
                        http::verb::post,
                        user_agent,
                        timeout,
                        body,
                        "application/x-www-form-urlencoded",
                        headers);
}

} // namespace tqsdk::util
