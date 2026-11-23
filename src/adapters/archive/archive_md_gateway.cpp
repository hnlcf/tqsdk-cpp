#include "tqsdk/adapters/archive/archive_md_gateway.h"

#include <boost/beast/core.hpp>
#include <boost/beast/http.hpp>

namespace tqsdk::archive {

namespace beast = boost::beast;
namespace http  = boost::beast::http;
using tcp       = boost::asio::ip::tcp;

namespace {

std::string url_encode(std::string_view value) {
    static constexpr char hex[] = "0123456789ABCDEF";
    std::string           out;
    out.reserve(value.size());
    for (unsigned char c : value) {
        if (std::isalnum(c) != 0 || c == '-' || c == '_' || c == '.' || c == '~' || c == '@') {
            out.push_back(static_cast<char>(c));
        } else {
            out.push_back('%');
            out.push_back(hex[c >> 4]);
            out.push_back(hex[c & 0x0F]);
        }
    }
    return out;
}

} // namespace

ArchiveMdGateway::ArchiveMdGateway(asio::any_io_executor ex,
                                   std::string           endpoint,
                                   std::string           token)
    : ex_(ex),
      endpoint_(parse_endpoint(endpoint)),
      token_(std::move(token)),
      channel_(ex) {}

ArchiveMdGateway::~ArchiveMdGateway() {
    channel_.close();
}

ArchiveMdGateway::Endpoint ArchiveMdGateway::parse_endpoint(const std::string& endpoint) {
    Endpoint    out;
    std::string value = endpoint;
    if (value.rfind("http://", 0) == 0) {
        value.erase(0, 7);
    } else if (value.rfind("https://", 0) == 0) {
        value.erase(0, 8);
    }
    const auto slash     = value.find('/');
    const auto host_port = value.substr(0, slash);
    out.path             = slash == std::string::npos ? "/" : value.substr(slash);
    const auto colon     = host_port.rfind(':');
    if (colon == std::string::npos) {
        out.host = host_port;
        out.port = "80";
    } else {
        out.host = host_port.substr(0, colon);
        out.port = host_port.substr(colon + 1);
    }
    if (out.host.empty()) {
        out.host = "127.0.0.1";
    }
    if (out.path.empty()) {
        out.path = "/";
    }
    return out;
}

std::string ArchiveMdGateway::base_target(const std::string& path) const {
    if (endpoint_.path.empty() || endpoint_.path == "/") {
        return path;
    }
    return endpoint_.path + path;
}

asio::awaitable<std::expected<nlohmann::json, std::string>>
ArchiveMdGateway::get_json(const std::string& target) {
    try {
        tcp::resolver resolver(ex_);
        const auto    results =
            co_await resolver.async_resolve(endpoint_.host, endpoint_.port, asio::use_awaitable);
        beast::tcp_stream stream(ex_);
        stream.expires_after(std::chrono::seconds(10));
        co_await stream.async_connect(results, asio::use_awaitable);

        http::request<http::string_body> request{http::verb::get, target, 11};
        request.set(http::field::host, endpoint_.host);
        request.set(http::field::accept, "application/json");
        if (!token_.empty()) {
            request.set(http::field::authorization, "Bearer " + token_);
        }
        co_await http::async_write(stream, request, asio::use_awaitable);

        beast::flat_buffer                buffer;
        http::response<http::string_body> response;
        co_await http::async_read(stream, buffer, response, asio::use_awaitable);
        if (response.result() != http::status::ok) {
            co_return std::unexpected(
                fmt::format("archive HTTP {}: {}", response.result_int(), response.body()));
        }
        try {
            co_return nlohmann::json::parse(response.body());
        } catch (const std::exception& e) {
            co_return std::unexpected("archive JSON parse failed: " + std::string(e.what()));
        }
    } catch (const std::exception& e) {
        co_return std::unexpected("archive HTTP request failed: " + std::string(e.what()));
    }
}

asio::awaitable<void> ArchiveMdGateway::start() {
    started_ = true;
    co_return;
}

asio::awaitable<void> ArchiveMdGateway::stop() {
    started_ = false;
    channel_.close();
    co_return;
}

asio::awaitable<void> ArchiveMdGateway::subscribe(const std::vector<std::string>& symbols) {
    // archive 不提供实时 quote；此网关只用于 K 线历史/回放。
    (void)symbols;
    co_return;
}

asio::awaitable<void>
ArchiveMdGateway::subscribe_kline(const std::string& symbol, int64_t duration_ns, int view_width) {
    const std::string owned_symbol = symbol;
    const auto        now_ns       = std::chrono::duration_cast<std::chrono::nanoseconds>(
                                         std::chrono::system_clock::now().time_since_epoch())
                                         .count();
    const auto        target =
        base_target(fmt::format("/v1/klines?symbol={}&duration_ns={}&before_ns={}&limit={}",
                                url_encode(owned_symbol),
                                duration_ns,
                                now_ns + duration_ns,
                                std::max(1, view_width)));
    SPDLOG_DEBUG("[ArchiveMd] subscribe_kline {} {} width={} target={}",
                 owned_symbol,
                 duration_ns,
                 view_width,
                 target);
    auto page = co_await get_json(target);
    if (!page) {
        SPDLOG_WARN("[ArchiveMd] subscribe_kline failed: {}", page.error());
        co_await channel_.async_send(
            MarketDataEvent{MarketDataEvent::Kind::Error, nlohmann::json{}, page.error()});
        co_return;
    }
    SPDLOG_DEBUG("[ArchiveMd] subscribe_kline {} got {} bars",
                 owned_symbol,
                 page->contains("bars") && (*page)["bars"].is_array() ? (*page)["bars"].size() : 0);
    if (!page->contains("bars") || !(*page)["bars"].is_array()) {
        co_await channel_.async_send(MarketDataEvent{
            MarketDataEvent::Kind::Error, nlohmann::json{}, "archive page has no bars array"});
        co_return;
    }
    nlohmann::json klines                             = nlohmann::json::object();
    klines[owned_symbol]                              = nlohmann::json::object();
    klines[owned_symbol][std::to_string(duration_ns)] = (*page)["bars"];
    nlohmann::json diff{{"klines", std::move(klines)}};
    co_await channel_.async_send(MarketDataEvent{MarketDataEvent::Kind::Diff, std::move(diff), {}});
}

asio::awaitable<KlineHistoryResult> ArchiveMdGateway::fetch_kline_history(const std::string& symbol,
                                                                          int64_t duration_ns,
                                                                          int64_t before_ns,
                                                                          int     limit) {
    const std::string owned_symbol = symbol;
    if (owned_symbol.empty() || duration_ns <= 0 || before_ns <= 0 || limit <= 0) {
        co_return std::unexpected("invalid archive kline history request");
    }
    const auto target =
        base_target(fmt::format("/v1/klines?symbol={}&duration_ns={}&before_ns={}&limit={}",
                                url_encode(owned_symbol),
                                duration_ns,
                                before_ns,
                                limit));
    auto page = co_await get_json(target);
    if (!page) {
        co_return std::unexpected(page.error());
    }
    if (!page->contains("bars") || !(*page)["bars"].is_array()) {
        co_return std::unexpected("archive page has no bars array");
    }
    KlineHistoryPage result;
    result.has_more = page->value("has_more", false);
    result.source   = page->value("source", std::string{"archive"});
    for (const auto& item : (*page)["bars"]) {
        try {
            result.bars.push_back(item.get<KlineBar>());
        } catch (const std::exception& e) {
            co_return std::unexpected("invalid archive bar: " + std::string(e.what()));
        }
    }
    co_return result;
}

asio::awaitable<std::expected<ArchiveMdGateway::Coverage, std::string>>
ArchiveMdGateway::coverage(const std::string& symbol, int64_t duration_ns) {
    const std::string owned_symbol = symbol;
    if (owned_symbol.empty() || duration_ns <= 0) {
        co_return std::unexpected("invalid archive coverage request");
    }
    const auto target = base_target(fmt::format(
        "/v1/coverage?symbol={}&duration_ns={}", url_encode(owned_symbol), duration_ns));
    auto       body   = co_await get_json(target);
    if (!body) {
        co_return std::unexpected(body.error());
    }
    Coverage out;
    out.found =
        body->value("latest_ns", int64_t{0}) > 0 || body->value("earliest_ns", int64_t{0}) > 0;
    out.history_complete = body->value("history_complete", false);
    out.earliest_ns      = body->value("earliest_ns", int64_t{0});
    out.latest_ns        = body->value("latest_ns", int64_t{0});
    out.status           = body->value("status", std::string{});
    co_return out;
}

asio::awaitable<std::expected<HistoryCoverage, std::string>>
ArchiveMdGateway::history_coverage(const std::string& symbol, int64_t duration_ns) {
    co_return co_await coverage(symbol, duration_ns);
}

nlohmann::json ArchiveMdGateway::metrics() const {
    return nlohmann::json{
        {"kind", "archive"},
        {"endpoint", fmt::format("http://{}:{}{}", endpoint_.host, endpoint_.port, endpoint_.path)},
        {"started", started_},
    };
}

} // namespace tqsdk::archive
