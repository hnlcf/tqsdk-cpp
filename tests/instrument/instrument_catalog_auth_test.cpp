#include "tqsdk/base/pch.h"

#include "tqsdk/base/auth/auth_token_source.h"
#include "tqsdk/node/instrument/instrument_catalog.h"

#include <unistd.h>
#include <arpa/inet.h>
#include <netinet/in.h>
#include <sys/socket.h>

#include <fstream>

namespace {

class FakeAuthTokenSource final : public tqsdk::AuthTokenSource {
public:
    std::string user_agent() const override { return "tqsdk-test-agent"; }
    std::string authorization_header() override { return "Bearer test-token"; }
};

std::string lower(std::string value) {
    std::transform(value.begin(), value.end(), value.begin(), [](unsigned char c) {
        return static_cast<char>(std::tolower(c));
    });
    return value;
}

} // namespace

TEST(InstrumentCatalogAuth, UsesAuthTokenSourceForDownload) {
    const std::string body =
        R"({"SHFE.rb2701":{"class":"FUTURE","instrument_id":"SHFE.rb2701","exchange_id":"SHFE","ins_id":"rb2701","ins_name":"thread","expired":false}})";
    const auto output = fmt::format("/tmp/tqsdk_catalog_auth_{}.json", ::getpid());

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

    std::string authorization;
    std::string user_agent;
    std::thread server_thread([&] {
        int client = ::accept(server, nullptr, nullptr);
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
            std::string_view view{line.begin(), line.end()};
            const auto       colon = view.find(':');
            if (colon == std::string_view::npos) {
                continue;
            }
            const auto key   = lower(std::string(view.substr(0, colon)));
            auto       value = std::string(view.substr(colon + 1));
            while (!value.empty() && (value.front() == ' ' || value.front() == '\t')) {
                value.erase(value.begin());
            }
            if (key == "authorization") {
                authorization = value;
            } else if (key == "user-agent") {
                user_agent = value;
            }
        }
        const auto response = fmt::format("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n"
                                          "Content-Length: {}\r\nConnection: close\r\n\r\n{}",
                                          body.size(),
                                          body);
        (void)::write(client, response.data(), response.size());
        ::close(client);
    });

    auto                             auth = std::make_shared<FakeAuthTokenSource>();
    tqsdk::InstrumentCatalog::Config cfg;
    cfg.enabled = true;
    cfg.file    = output;
    cfg.url     = fmt::format("http://127.0.0.1:{}/symbol.json", port);
    tqsdk::InstrumentCatalog catalog(cfg, auth);

    const bool refreshed = catalog.refresh_now();
    ::close(server);
    server_thread.join();

    EXPECT_TRUE(refreshed);
    EXPECT_EQ(authorization, "Bearer test-token");
    EXPECT_NE(user_agent.find("tqsdk-test-agent"), std::string::npos);
    EXPECT_TRUE(catalog.find("SHFE.rb2701").has_value());

    std::error_code ec;
    std::filesystem::remove(output, ec);
}
