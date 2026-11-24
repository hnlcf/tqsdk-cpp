#include "tqsdk/base/pch.h"

#include "tqsdk/base/util/http_download.h"

#include <unistd.h>
#include <arpa/inet.h>
#include <netinet/in.h>
#include <sys/socket.h>

#include <array>
#include <thread>

using namespace tqsdk;

namespace {

std::string lower_ascii(std::string value) {
    std::transform(value.begin(), value.end(), value.begin(), [](unsigned char c) {
        return static_cast<char>(std::tolower(c));
    });
    return value;
}

void write_all(int fd, const char* data, std::size_t size) {
    while (size > 0) {
        const auto written = ::write(fd, data, size);
        if (written <= 0) {
            return;
        }
        data += written;
        size -= static_cast<std::size_t>(written);
    }
}

} // namespace

TEST(HttpDownload, InvalidSchemeReturnsError) {
    const auto result = util::http_get("ftp://example.invalid/file");
    ASSERT_FALSE(result);
    EXPECT_EQ(result.error().code, util::HttpErrorCode::invalid_url);
    EXPECT_FALSE(result.error().detail.empty());
}

TEST(HttpDownload, InvalidHostReturnsError) {
    const auto result = util::http_get("http:///missing-host");
    ASSERT_FALSE(result);
    EXPECT_EQ(result.error().code, util::HttpErrorCode::invalid_url);
}

TEST(HttpDownload, RequestsAndDecodesGzip) {
    constexpr std::array<unsigned char, 31> gzip_body{
        0x1f, 0x8b, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x02, 0x03, 0xab,
        0x56, 0xca, 0xcf, 0x56, 0xb2, 0x2a, 0x29, 0x2a, 0x4d, 0xad, 0x05,
        0x00, 0x90, 0x5f, 0xd4, 0xa7, 0x0b, 0x00, 0x00, 0x00,
    };

    int server = ::socket(AF_INET, SOCK_STREAM, 0);
    ASSERT_GE(server, 0);
    sockaddr_in addr{};
    addr.sin_family      = AF_INET;
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    addr.sin_port        = 0;
    ASSERT_EQ(::bind(server, reinterpret_cast<sockaddr*>(&addr), sizeof(addr)), 0);
    ASSERT_EQ(::listen(server, 1), 0);
    socklen_t addr_len = sizeof(addr);
    ASSERT_EQ(::getsockname(server, reinterpret_cast<sockaddr*>(&addr), &addr_len), 0);
    const auto port = ntohs(addr.sin_port);

    std::string accept_encoding;
    std::thread server_thread([&] {
        const int client = ::accept(server, nullptr, nullptr);
        if (client < 0) {
            return;
        }
        std::string            request;
        std::array<char, 4096> buffer{};
        while (request.find("\r\n\r\n") == std::string::npos) {
            const auto n = ::read(client, buffer.data(), buffer.size());
            if (n <= 0) {
                break;
            }
            request.append(buffer.data(), static_cast<std::size_t>(n));
        }
        for (const auto& line : std::views::split(request, std::string_view("\r\n"))) {
            const std::string_view view{line.begin(), line.end()};
            const auto             colon = view.find(':');
            if (colon == std::string_view::npos) {
                continue;
            }
            if (lower_ascii(std::string(view.substr(0, colon))) == "accept-encoding") {
                auto value = std::string(view.substr(colon + 1));
                while (!value.empty() && (value.front() == ' ' || value.front() == '\t')) {
                    value.erase(value.begin());
                }
                accept_encoding = std::move(value);
            }
        }
        const std::string header = "HTTP/1.1 200 OK\r\n"
                                   "Content-Type: application/json\r\n"
                                   "Content-Encoding: gzip\r\n"
                                   "Content-Length: 31\r\n"
                                   "Connection: close\r\n\r\n";
        write_all(client, header.data(), header.size());
        write_all(client, reinterpret_cast<const char*>(gzip_body.data()), gzip_body.size());
        ::close(client);
    });

    const auto result = util::http_get(fmt::format("http://127.0.0.1:{}/symbol.json", port));
    ::close(server);
    server_thread.join();

    ASSERT_TRUE(result) << result.error().detail;
    EXPECT_EQ(*result, R"({"ok":true})");
    EXPECT_NE(accept_encoding.find("gzip"), std::string::npos);
}

static_assert(util::http_error_name(util::HttpErrorCode::tls) == "tls");
