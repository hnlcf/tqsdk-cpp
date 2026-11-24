#include "tqsdk/archive/archive_http_server.h"

#include <boost/beast/core.hpp>
#include <boost/beast/http.hpp>

#include "archive_tick_writer.h"

#include <thread>

namespace tqsdk::archive {

namespace beast = boost::beast;
namespace http  = boost::beast::http;
using tcp       = boost::asio::ip::tcp;

namespace {

std::string exchange_from_symbol(const std::string& symbol) {
    const auto dot = symbol.find('.');
    if (dot != std::string::npos && symbol.find('@') == std::string::npos) {
        return symbol.substr(0, dot);
    }
    const auto at = symbol.rfind('@');
    if (at != std::string::npos) {
        const auto exchange_dot = symbol.find('.', at + 1);
        if (exchange_dot != std::string::npos) {
            return symbol.substr(at + 1, exchange_dot - at - 1);
        }
    }
    return "UNKNOWN";
}

std::filesystem::path tick_partition_dir(const std::filesystem::path& ticks_dir, const Tick& tick) {
    const auto& datetime = tick.datetime;
    const auto  year     = datetime.size() >= 4 ? datetime.substr(0, 4) : "unknown";
    const auto  month    = datetime.size() >= 7 ? datetime.substr(5, 2) : "unknown";
    return ticks_dir / fmt::format("exchange={}", exchange_from_symbol(tick.instrument_id)) /
           fmt::format("year={}", year) / fmt::format("month={}", month);
}

std::string url_decode(std::string_view input) {
    std::string out;
    out.reserve(input.size());
    for (std::size_t i = 0; i < input.size(); ++i) {
        if (input[i] == '%' && i + 2 < input.size()) {
            auto hex = [](char c) -> int {
                if (c >= '0' && c <= '9') {
                    return c - '0';
                }
                if (c >= 'a' && c <= 'f') {
                    return c - 'a' + 10;
                }
                if (c >= 'A' && c <= 'F') {
                    return c - 'A' + 10;
                }
                return -1;
            };
            const int hi = hex(input[i + 1]);
            const int lo = hex(input[i + 2]);
            if (hi >= 0 && lo >= 0) {
                out.push_back(static_cast<char>((hi << 4) | lo));
                i += 2;
                continue;
            }
        }
        out.push_back(input[i] == '+' ? ' ' : input[i]);
    }
    return out;
}

std::map<std::string, std::string> parse_query(std::string_view target) {
    std::map<std::string, std::string> out;
    const auto                         query_pos = target.find('?');
    if (query_pos == std::string_view::npos) {
        return out;
    }
    auto query = target.substr(query_pos + 1);
    while (!query.empty()) {
        const auto amp  = query.find('&');
        const auto pair = query.substr(0, amp);
        const auto eq   = pair.find('=');
        if (eq != std::string_view::npos) {
            out[url_decode(pair.substr(0, eq))] = url_decode(pair.substr(eq + 1));
        }
        if (amp == std::string_view::npos) {
            break;
        }
        query = query.substr(amp + 1);
    }
    return out;
}

bool parse_int64(std::string_view text, int64_t& out) {
    if (text.empty()) {
        return false;
    }
    const auto* begin  = text.data();
    const auto* end    = text.data() + text.size();
    auto        result = std::from_chars(begin, end, out);
    return result.ec == std::errc{} && result.ptr == end;
}

std::pair<unsigned, std::string> json_response(unsigned status, nlohmann::json body) {
    return {status, body.dump()};
}

} // namespace

ArchiveHttpServer::ArchiveHttpServer(ArchiveDb&               db,
                                     std::string              bind_address,
                                     int                      port,
                                     std::string              token,
                                     std::filesystem::path    ticks_dir,
                                     ControlHandler           control,
                                     std::vector<std::string> allowed_prefixes,
                                     bool                     allow_ingest)
    : db_(db),
      bind_(std::move(bind_address)),
      requested_port_(port),
      token_(std::move(token)),
      ticks_dir_(std::move(ticks_dir)),
      control_(std::move(control)),
      allowed_prefixes_(std::move(allowed_prefixes)),
      allow_ingest_(allow_ingest) {}

ArchiveHttpServer::~ArchiveHttpServer() {
    stop();
}

bool ArchiveHttpServer::listen(std::string& error) {
    try {
        tcp::endpoint endpoint(asio::ip::make_address(bind_),
                               static_cast<unsigned short>(requested_port_));
        acceptor_ = std::make_unique<tcp::acceptor>(io_);
        acceptor_->open(endpoint.protocol());
        acceptor_->set_option(tcp::acceptor::reuse_address(true));
        acceptor_->bind(endpoint);
        acceptor_->listen(asio::socket_base::max_listen_connections);
        return true;
    } catch (const std::exception& e) {
        error = e.what();
        return false;
    }
}

std::uint16_t ArchiveHttpServer::port() const {
    if (!acceptor_ || !acceptor_->is_open()) {
        return 0;
    }
    return acceptor_->local_endpoint().port();
}

void ArchiveHttpServer::stop() {
    running_ = false;
    if (acceptor_) {
        boost::system::error_code ec;
        acceptor_->close(ec);
    }
}

void ArchiveHttpServer::run_one() {
    if (!acceptor_) {
        return;
    }
    beast::tcp_stream         stream(io_);
    boost::system::error_code ec;
    (void)acceptor_->accept(stream.socket(), ec);
    if (ec) {
        return;
    }
    stream.expires_after(std::chrono::seconds(10));
    beast::flat_buffer               buffer;
    http::request<http::string_body> request;
    http::read(stream, buffer, request, ec);
    if (ec) {
        return;
    }
    auto [status, body] = handle_request(request.method_string(),
                                         request.target(),
                                         request[http::field::authorization],
                                         request.body());
    http::response<http::string_body> response{static_cast<http::status>(status),
                                               request.version()};
    response.set(http::field::server, "tqsdk-archived");
    response.set(http::field::content_type, "application/json; charset=utf-8");
    response.keep_alive(false);
    response.body() = std::move(body);
    response.prepare_payload();
    http::write(stream, response, ec);
    (void)stream.socket().shutdown(tcp::socket::shutdown_send, ec);
}

void ArchiveHttpServer::run() {
    if (!acceptor_) {
        return;
    }
    running_ = true;
    boost::system::error_code ec;
    acceptor_->non_blocking(true, ec);
    while (running_) {
        run_one();
        if (!running_) {
            break;
        }
        // 非阻塞 accept + 50ms 轮询，使 stop() 能在独立线程中可靠收敛；
        // 服务本身是本地低频查询，不需要忙等。
        std::this_thread::sleep_for(std::chrono::milliseconds(50));
    }
}

std::pair<unsigned, std::string> ArchiveHttpServer::handle_request(std::string_view method,
                                                                   std::string_view target,
                                                                   std::string_view authorization,
                                                                   std::string_view body) {
    const auto path_end = target.find('?');
    const auto path     = std::string(target.substr(0, path_end));

    if (!token_.empty()) {
        const auto expected = "Bearer " + token_;
        if (authorization != expected && authorization != token_) {
            return json_response(401, {{"error", "unauthorized"}});
        }
    }
    if (!allowed_prefixes_.empty() &&
        std::none_of(allowed_prefixes_.begin(), allowed_prefixes_.end(), [&](const auto& prefix) {
            return path.rfind(prefix, 0) == 0;
        })) {
        return json_response(404, {{"error", "not found"}});
    }

    if (path == "/healthz") {
        return json_response(200, {{"ok", true}, {"service", "tqsdk-archived"}});
    }
    if (control_ && (path.rfind("/v1/jobs", 0) == 0 || path.rfind("/v1/services", 0) == 0 ||
                     path == "/v1/shutdown")) {
        return control_(method, target, body);
    }
    if (path == "/v1/status") {
        return json_response(200, db_.status_json(false));
    }

    const auto query = parse_query(target);
    if (path == "/v1/klines") {
        const auto symbol_it = query.find("symbol");
        const auto dur_it    = query.find("duration_ns");
        if (symbol_it == query.end() || dur_it == query.end()) {
            return json_response(400, {{"error", "symbol and duration_ns are required"}});
        }
        int64_t duration = 0;
        if (!parse_int64(dur_it->second, duration) || duration <= 0) {
            return json_response(400, {{"error", "invalid duration_ns"}});
        }
        int limit = 1000;
        if (auto it = query.find("limit"); it != query.end()) {
            int64_t parsed = 0;
            if (!parse_int64(it->second, parsed) || parsed <= 0) {
                return json_response(400, {{"error", "invalid limit"}});
            }
            limit = static_cast<int>(std::clamp<int64_t>(parsed, 1, 5000));
        }

        if (auto it = query.find("before_ns"); it != query.end()) {
            int64_t before = 0;
            if (!parse_int64(it->second, before) || before <= 0) {
                return json_response(400, {{"error", "invalid before_ns"}});
            }
            auto page = db_.page_before(symbol_it->second, duration, before, limit);
            if (!page) {
                return json_response(500, {{"error", page.error()}});
            }
            nlohmann::json bars = nlohmann::json::array();
            for (const auto& bar : page->bars) {
                bars.push_back(bar);
            }
            nlohmann::json out{
                {"symbol", symbol_it->second},
                {"duration_ns", duration},
                {"bars", std::move(bars)},
                {"has_more", page->has_more},
                {"source", "archive"},
                {"limit", limit},
            };
            if (!page->bars.empty()) {
                out["next_before"] = page->bars.front().datetime;
            }
            return json_response(200, std::move(out));
        }

        int64_t start = 0;
        int64_t end   = std::numeric_limits<int64_t>::max();
        if (auto it = query.find("start_ns"); it != query.end()) {
            if (!parse_int64(it->second, start)) {
                return json_response(400, {{"error", "invalid start_ns"}});
            }
        }
        if (auto it = query.find("end_ns"); it != query.end()) {
            if (!parse_int64(it->second, end)) {
                return json_response(400, {{"error", "invalid end_ns"}});
            }
        }
        auto rows = db_.page_range(symbol_it->second, duration, start, end, limit);
        if (!rows) {
            return json_response(500, {{"error", rows.error()}});
        }
        nlohmann::json bars = nlohmann::json::array();
        for (const auto& bar : *rows) {
            bars.push_back(bar);
        }
        return json_response(200,
                             {{"symbol", symbol_it->second},
                              {"duration_ns", duration},
                              {"bars", std::move(bars)},
                              {"has_more", false},
                              {"source", "archive"},
                              {"limit", limit}});
    }

    if (path == "/v1/coverage") {
        const auto symbol_it = query.find("symbol");
        const auto dur_it    = query.find("duration_ns");
        if (symbol_it == query.end() || dur_it == query.end()) {
            return json_response(400, {{"error", "symbol and duration_ns are required"}});
        }
        int64_t duration = 0;
        if (!parse_int64(dur_it->second, duration) || duration <= 0) {
            return json_response(400, {{"error", "invalid duration_ns"}});
        }
        auto state = db_.series_state(symbol_it->second, duration);
        if (!state) {
            return json_response(500, {{"error", state.error()}});
        }
        return json_response(200,
                             {{"symbol", state->symbol},
                              {"duration_ns", state->duration_ns},
                              {"earliest_ns", state->earliest_ns},
                              {"latest_ns", state->latest_ns},
                              {"complete_before_ns", state->complete_before_ns},
                              {"history_complete", state->history_complete},
                              {"last_probe_ns", state->last_probe_ns},
                              {"status", state->status},
                              {"last_error", state->last_error},
                              {"last_run_ns", state->last_run_ns}});
    }

    if (path == "/v1/ticks/ingest" && method == "POST") {
        if (!allow_ingest_) {
            return json_response(404, {{"error", "tick ingest is disabled on this listener"}});
        }
        if (ticks_dir_.empty()) {
            return json_response(501, {{"error", "ticks_dir is not configured"}});
        }
        try {
            auto request = nlohmann::json::parse(std::string(body));
            if (!request.contains("ticks") || !request["ticks"].is_array()) {
                return json_response(400, {{"error", "ticks array is required"}});
            }
            if (tick_writer_ != nullptr) {
                std::string error;
                const auto  result = tick_writer_->ingest_json(request, error);
                if (!error.empty()) {
                    return json_response(503, {{"error", error}});
                }
                return json_response(200,
                                     {{"ok", true},
                                      {"accepted", result.accepted},
                                      {"duplicate", result.duplicate},
                                      {"invalid", result.invalid},
                                      {"duplicated", result.duplicated}});
            }
            std::map<std::filesystem::path, std::vector<Tick>> groups;
            for (const auto& item : request["ticks"]) {
                auto tick = item.get<Tick>();
                if (tick.instrument_id.empty() || tick.datetime.empty()) {
                    continue;
                }
                groups[tick_partition_dir(ticks_dir_, tick)].push_back(std::move(tick));
            }
            static std::atomic<uint64_t> sequence{0};
            const auto  stamp    = std::chrono::duration_cast<std::chrono::microseconds>(
                                       std::chrono::system_clock::now().time_since_epoch())
                                       .count();
            std::size_t accepted = 0;
            for (auto& [dir, ticks] : groups) {
                std::string error;
                const auto  file =
                    dir / fmt::format("part-{}-{:06}.parquet", stamp, sequence.fetch_add(1));
                if (!db_.write_ticks_parquet(ticks, file, error)) {
                    return json_response(500, {{"error", error}});
                }
                accepted += ticks.size();
            }
            return json_response(200,
                                 {{"ok", true}, {"accepted", accepted}, {"files", groups.size()}});
        } catch (const std::exception& e) {
            return json_response(400, {{"error", e.what()}});
        }
    }
    if (path == "/v1/ticks") {
        if (ticks_dir_.empty()) {
            return json_response(501, {{"error", "ticks_dir is not configured"}});
        }
        const auto symbol_it = query.find("symbol");
        if (symbol_it == query.end()) {
            return json_response(400, {{"error", "symbol is required"}});
        }
        int limit = 100;
        if (auto it = query.find("limit"); it != query.end()) {
            int64_t parsed = 0;
            if (!parse_int64(it->second, parsed) || parsed <= 0) {
                return json_response(400, {{"error", "invalid limit"}});
            }
            limit = static_cast<int>(std::clamp<int64_t>(parsed, 1, 10000));
        }
        auto ticks = db_.read_ticks(ticks_dir_, symbol_it->second, limit);
        if (!ticks) {
            return json_response(500, {{"error", ticks.error()}});
        }
        nlohmann::json items = nlohmann::json::array();
        for (const auto& tick : *ticks) {
            items.push_back(tick);
        }
        return json_response(
            200, {{"symbol", symbol_it->second}, {"ticks", std::move(items)}, {"limit", limit}});
    }
    return json_response(404, {{"error", "not found"}});
}

} // namespace tqsdk::archive
