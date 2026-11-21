#include "tqsdk/base/pch.h"

#include "tqsdk/node/instrument/instrument_catalog.h"

#include <unistd.h>
#include <arpa/inet.h>
#include <netinet/in.h>
#include <sys/socket.h>

#include <fstream>

namespace {

class RawHttpServer {
public:
    explicit RawHttpServer(std::vector<std::string> responses)
        : responses_(std::move(responses)) {
        fd_ = ::socket(AF_INET, SOCK_STREAM, 0);
        if (fd_ < 0) {
            throw std::runtime_error("socket failed");
        }
        int one = 1;
        ::setsockopt(fd_, SOL_SOCKET, SO_REUSEADDR, &one, sizeof(one));
        sockaddr_in addr{};
        addr.sin_family      = AF_INET;
        addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        addr.sin_port        = 0;
        if (::bind(fd_, reinterpret_cast<sockaddr*>(&addr), sizeof(addr)) != 0 ||
            ::listen(fd_, 4) != 0) {
            ::close(fd_);
            throw std::runtime_error("bind/listen failed");
        }
        socklen_t len = sizeof(addr);
        if (::getsockname(fd_, reinterpret_cast<sockaddr*>(&addr), &len) != 0) {
            ::close(fd_);
            throw std::runtime_error("getsockname failed");
        }
        port_   = ntohs(addr.sin_port);
        thread_ = std::jthread([this] { serve(); });
    }

    ~RawHttpServer() {
        if (fd_ >= 0) {
            ::close(fd_);
            fd_ = -1;
        }
    }

    std::uint16_t port() const noexcept { return port_; }

private:
    void serve() {
        for (const auto& response : responses_) {
            int client = ::accept(fd_, nullptr, nullptr);
            if (client < 0) {
                return;
            }
            std::string            request;
            std::array<char, 4096> buf{};
            while (request.find("\r\n\r\n") == std::string::npos) {
                const auto n = ::read(client, buf.data(), buf.size());
                if (n <= 0) {
                    break;
                }
                request.append(buf.data(), static_cast<std::size_t>(n));
            }
            std::size_t sent = 0;
            while (sent < response.size()) {
                const auto n = ::write(client, response.data() + sent, response.size() - sent);
                if (n <= 0) {
                    break;
                }
                sent += static_cast<std::size_t>(n);
            }
            ::close(client);
        }
    }

    int                      fd_   = -1;
    std::uint16_t            port_ = 0;
    std::vector<std::string> responses_;
    std::jthread             thread_;
};

std::string http_response(std::string_view body, bool truncate) {
    const auto declared = truncate ? body.size() + 512 : body.size();
    return fmt::format("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n"
                       "Content-Length: {}\r\nConnection: close\r\n\r\n{}",
                       declared,
                       body);
}

std::string catalog_body() {
    return R"({"SHFE.rb2701":{"class":"FUTURE","instrument_id":"SHFE.rb2701","exchange_id":"SHFE","ins_id":"rb2701","ins_name":"thread","expired":false}})";
}

} // namespace

TEST(InstrumentCatalogRetry, TruncatedResponseThenSuccess) {
    const auto    output = fmt::format("/tmp/tqsdk_catalog_retry_{}.json", ::getpid());
    RawHttpServer server({
        http_response(catalog_body().substr(0, 24), true),
        http_response(catalog_body(), false),
    });

    tqsdk::InstrumentCatalog::Config cfg;
    cfg.enabled          = true;
    cfg.file             = output;
    cfg.url              = fmt::format("http://127.0.0.1:{}/symbol.json", server.port());
    cfg.download_retries = 2;
    cfg.retry_backoff    = std::chrono::milliseconds{0};

    tqsdk::InstrumentCatalog catalog(cfg);
    EXPECT_TRUE(catalog.refresh_now());
    EXPECT_TRUE(catalog.find("SHFE.rb2701").has_value());

    std::error_code ec;
    std::filesystem::remove(output, ec);
}

TEST(InstrumentCatalogRetry, FailedRefreshKeepsLastGoodFile) {
    const auto output = fmt::format("/tmp/tqsdk_catalog_last_good_{}.json", ::getpid());
    {
        std::ofstream out(output, std::ios::binary | std::ios::trunc);
        out << catalog_body();
    }
    const auto before = [&] {
        std::ifstream in(output, std::ios::binary);
        return std::string{std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>()};
    }();

    RawHttpServer server({
        http_response("{\"broken\":", false),
        http_response("{\"also_broken\":", false),
    });

    tqsdk::InstrumentCatalog::Config cfg;
    cfg.enabled          = true;
    cfg.file             = output;
    cfg.url              = fmt::format("http://127.0.0.1:{}/symbol.json", server.port());
    cfg.download_retries = 2;
    cfg.retry_backoff    = std::chrono::milliseconds{0};

    tqsdk::InstrumentCatalog catalog(cfg);
    ASSERT_TRUE(catalog.load_local());
    EXPECT_FALSE(catalog.refresh_now());
    EXPECT_TRUE(catalog.find("SHFE.rb2701").has_value());

    std::ifstream     in(output, std::ios::binary);
    const std::string after{std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>()};
    EXPECT_EQ(after, before) << "failed refresh must not replace last-good file";

    std::error_code ec;
    std::filesystem::remove(output, ec);
}
