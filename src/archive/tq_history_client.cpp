#include "tqsdk/archive/tq_history_client.h"

#include "tqsdk/adapters/tq/tq_protocol.h"

#include <boost/beast/core.hpp>
#include <boost/beast/http.hpp>

namespace tqsdk::archive {

namespace beast = boost::beast;
namespace ssl   = boost::asio::ssl;
using tcp       = boost::asio::ip::tcp;
using boost::asio::use_awaitable;

namespace {

KlineBar parse_history_bar(const nlohmann::json& value) {
    KlineBar bar;
    if (!value.is_object()) {
        return bar;
    }
    auto number = [&]<typename T>(const char* key, T& dst) {
        if (auto it = value.find(key); it != value.end() && it->is_number()) {
            dst = it->get<T>();
        }
    };
    number("datetime", bar.datetime);
    number("open", bar.open);
    number("high", bar.high);
    number("low", bar.low);
    number("close", bar.close);
    number("volume", bar.volume);
    number("open_oi", bar.open_oi);
    number("close_oi", bar.close_oi);
    return bar;
}

int64_t now_ns() {
    return std::chrono::duration_cast<std::chrono::nanoseconds>(
               std::chrono::system_clock::now().time_since_epoch())
        .count();
}

std::string base64_encode(std::string_view input) {
    static constexpr char alphabet[] =
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    std::string out;
    out.reserve((input.size() + 2) / 3 * 4);
    for (std::size_t i = 0; i < input.size(); i += 3) {
        const uint32_t a = static_cast<unsigned char>(input[i]);
        const uint32_t b = i + 1 < input.size() ? static_cast<unsigned char>(input[i + 1]) : 0;
        const uint32_t c = i + 2 < input.size() ? static_cast<unsigned char>(input[i + 2]) : 0;
        const uint32_t n = (a << 16) | (b << 8) | c;
        out.push_back(alphabet[(n >> 18) & 0x3f]);
        out.push_back(alphabet[(n >> 12) & 0x3f]);
        out.push_back(i + 1 < input.size() ? alphabet[(n >> 6) & 0x3f] : '=');
        out.push_back(i + 2 < input.size() ? alphabet[n & 0x3f] : '=');
    }
    return out;
}

std::string proxy_connect_request(const std::string&            target_host,
                                  const std::string&            target_port,
                                  const TqHistoryClient::Proxy& proxy) {
    std::string request =
        fmt::format("CONNECT {}:{} HTTP/1.1\r\nHost: {}:{}\r\nProxy-Connection: Keep-Alive\r\n",
                    target_host,
                    target_port,
                    target_host,
                    target_port);
    if (!proxy.username.empty()) {
        const auto credentials = proxy.username + ":" + proxy.password;
        request += "Proxy-Authorization: Basic " + base64_encode(credentials) + "\r\n";
    }
    request += "\r\n";
    return request;
}

} // namespace

TqHistoryClient::TqHistoryClient(asio::any_io_executor ex, Options options)
    : ex_(ex),
      options_(std::move(options)),
      ssl_ctx_(ssl::context::tls_client),
      pace_timer_(ex) {
    hosts_.push_back(options_.host);
    for (const auto& host : options_.fallback_hosts) {
        if (host != options_.host) {
            hosts_.push_back(host);
        }
    }
    if (options_.ca_file.empty()) {
        ssl_ctx_.set_default_verify_paths();
    } else {
        ssl_ctx_.load_verify_file(options_.ca_file);
    }
    ssl_ctx_.set_verify_mode(ssl::verify_peer);
    if (!options_.proxies.empty()) {
        proxy_index_ = options_.proxy_index % options_.proxies.size();
    }
}

TqHistoryClient::~TqHistoryClient() {
    disconnect();
}

void TqHistoryClient::disconnect() noexcept {
    if (ws_) {
        boost::system::error_code ec;
        beast::get_lowest_layer(*ws_).shutdown(tcp::socket::shutdown_both, ec);
        beast::get_lowest_layer(*ws_).close(ec);
        ws_.reset();
    }
    connection_requests_ = 0;
}

asio::awaitable<std::expected<void, std::string>> TqHistoryClient::connect() {
    if (closed_) {
        co_return std::unexpected("history client is closed");
    }
    std::string last_error = "no TQ history host configured";

    // 没有代理时走一条直连路径；配置了代理池时按 proxy_index 轮换。
    const std::size_t proxy_attempts = options_.proxies.empty() ? 1 : options_.proxies.size();
    for (std::size_t proxy_attempt = 0; proxy_attempt < proxy_attempts; ++proxy_attempt) {
        const TqHistoryClient::Proxy* proxy      = nullptr;
        std::size_t                   proxy_slot = 0;
        if (!options_.proxies.empty()) {
            proxy_slot = (options_.proxy_index + proxy_attempt) % options_.proxies.size();
            proxy      = &options_.proxies[proxy_slot];
        }
        const std::string via =
            proxy == nullptr
                ? std::string{}
                : fmt::format(" via {}",
                              proxy->name.empty() ? fmt::format("{}:{}", proxy->host, proxy->port)
                                                  : proxy->name);
        for (std::size_t host_attempt = 0; host_attempt < hosts_.size(); ++host_attempt) {
            const auto  index = (host_index_ + host_attempt) % hosts_.size();
            const auto& host  = hosts_[index];
            try {
                const uint64_t generation = ++connect_generation_;
                auto           timed_out  = std::make_shared<std::atomic<bool>>(false);
                auto           active     = std::make_shared<std::atomic<bool>>(true);
                tcp::resolver  resolver(ex_);
                const auto     connect_host = proxy == nullptr ? host : proxy->host;
                const auto     connect_port =
                    proxy == nullptr ? options_.port : std::to_string(proxy->port);
                const auto results =
                    co_await resolver.async_resolve(connect_host, connect_port, use_awaitable);
                if (results.empty()) {
                    last_error = fmt::format(
                        "resolve {}:{} returned empty{}", connect_host, connect_port, via);
                    continue;
                }
                ws_ = std::make_unique<ws_stream>(ex_, ssl_ctx_);
                boost::system::error_code connect_ec;
                asio::steady_timer        connect_timer(ex_);
                connect_timer.expires_after(std::chrono::seconds(4));
                connect_timer.async_wait([this, generation, timed_out, active](
                                             const boost::system::error_code& timer_ec) {
                    if (!timer_ec && active->load()) {
                        timed_out->store(true);
                        if (generation == connect_generation_ && ws_) {
                            boost::system::error_code ignored;
                            beast::get_lowest_layer(*ws_).close(ignored);
                        }
                    }
                });
                co_await asio::async_connect(beast::get_lowest_layer(*ws_),
                                             results,
                                             asio::redirect_error(asio::use_awaitable, connect_ec));
                active->store(false);
                connect_timer.cancel();
                if (connect_ec || timed_out->load()) {
                    last_error = fmt::format("history connect {}:{} timed out/failed{}: {}",
                                             connect_host,
                                             connect_port,
                                             via,
                                             connect_ec.message());
                    disconnect();
                    continue;
                }

                if (proxy != nullptr) {
                    if (proxy->type != "http" && proxy->type != "mixed") {
                        last_error = fmt::format(
                            "unsupported proxy type '{}' for {}{}", proxy->type, proxy->host, via);
                        disconnect();
                        break;
                    }
                    const auto request = proxy_connect_request(host, options_.port, *proxy);
                    co_await asio::async_write(
                        beast::get_lowest_layer(*ws_), asio::buffer(request), use_awaitable);
                    beast::flat_buffer                                    proxy_buffer;
                    beast::http::response_parser<beast::http::empty_body> response;
                    response.header_limit(64 * 1024);
                    co_await beast::http::async_read_header(
                        beast::get_lowest_layer(*ws_), proxy_buffer, response, use_awaitable);
                    if (response.get().result_int() != 200) {
                        last_error = fmt::format("proxy CONNECT {}:{} returned {}{}",
                                                 proxy->host,
                                                 proxy->port,
                                                 response.get().result_int(),
                                                 via);
                        disconnect();
                        continue;
                    }
                }

                if (SSL_set_tlsext_host_name(ws_->next_layer().native_handle(), host.c_str()) ==
                    0) {
                    last_error = "history TLS SNI setup failed" + via;
                    disconnect();
                    continue;
                }
                ws_->next_layer().set_verify_callback(ssl::host_name_verification(host));
                co_await ws_->next_layer().async_handshake(ssl::stream_base::client, use_awaitable);

                beast::websocket::stream_base::timeout timeout{};
                timeout.handshake_timeout = std::chrono::seconds(8);
                timeout.idle_timeout =
                    std::chrono::seconds(std::max(10, options_.read_timeout_seconds));
                timeout.keep_alive_pings = false;
                ws_->set_option(timeout);

                beast::websocket::permessage_deflate pmd;
                pmd.client_enable          = true;
                pmd.server_enable          = true;
                pmd.client_max_window_bits = 15;
                ws_->set_option(pmd);
                ws_->set_option(beast::websocket::stream_base::decorator(
                    [host](beast::websocket::request_type& req) {
                        req.set(beast::http::field::host, host);
                    }));
                co_await ws_->async_handshake(host, options_.path, use_awaitable);
                host_index_          = index;
                proxy_index_         = proxy_slot;
                active_host_         = host;
                active_proxy_        = proxy == nullptr ? std::string{} : proxy->name;
                connection_requests_ = 0;
                ++reconnects_;
                co_return std::expected<void, std::string>{};
            } catch (const std::exception& e) {
                last_error =
                    fmt::format("history connect {}:{} failed{}: {}",
                                proxy == nullptr ? host : proxy->host,
                                proxy == nullptr ? options_.port : std::to_string(proxy->port),
                                via,
                                e.what());
                disconnect();
            }
        }
    }
    if (options_.proxies.size() > 1) {
        proxy_index_ = (proxy_index_ + 1) % options_.proxies.size();
    }
    co_return std::unexpected(last_error);
}

asio::awaitable<std::expected<void, std::string>>
TqHistoryClient::send_json(const nlohmann::json& command) {
    if (!ws_) {
        co_return std::unexpected("history connection is not open");
    }
    try {
        const auto payload = command.dump();
        co_await ws_->async_write(asio::buffer(payload), use_awaitable);
        co_return std::expected<void, std::string>{};
    } catch (const std::exception& e) {
        if (options_.proxies.size() > 1) {
            proxy_index_ = (proxy_index_ + 1) % options_.proxies.size();
        }
        disconnect();
        co_return std::unexpected(fmt::format("history write failed: {}", e.what()));
    }
}

asio::awaitable<std::expected<nlohmann::json, std::string>> TqHistoryClient::read_json() {
    if (!ws_) {
        co_return std::unexpected("history connection is not open");
    }
    try {
        buffer_.consume(buffer_.size());
        co_await ws_->async_read(buffer_, use_awaitable);
        const auto text = beast::buffers_to_string(buffer_.data());
        co_return nlohmann::json::parse(text);
    } catch (const std::exception& e) {
        if (options_.proxies.size() > 1) {
            proxy_index_ = (proxy_index_ + 1) % options_.proxies.size();
        }
        disconnect();
        co_return std::unexpected(fmt::format("history read failed: {}", e.what()));
    }
}

std::string TqHistoryClient::make_chart_id() {
    // TQ 要求 32 位小写十六进制。连接内唯一即可；重连后允许重复。
    return fmt::format("{:032x}", request_count_ + 1);
}

asio::awaitable<void> TqHistoryClient::pace() {
    if (last_request_ns_ == 0 || options_.request_interval_ms <= 0) {
        last_request_ns_ = now_ns();
        co_return;
    }
    const int64_t wait_ns = static_cast<int64_t>(options_.request_interval_ms) * 1'000'000;
    const int64_t target  = last_request_ns_ + wait_ns;
    const int64_t current = now_ns();
    if (target > current) {
        pace_timer_.expires_after(std::chrono::nanoseconds(target - current));
        co_await pace_timer_.async_wait(use_awaitable);
    }
    last_request_ns_ = now_ns();
}

asio::awaitable<std::expected<TqHistoryClient::Page, std::string>>
TqHistoryClient::fetch(std::string symbol, int64_t duration_ns, int64_t before_ns, int limit) {
    if (closed_) {
        co_return std::unexpected("history client is closed");
    }
    if (symbol.empty() || duration_ns <= 0 || before_ns <= 0 || limit <= 0) {
        co_return std::unexpected("invalid kline history request");
    }
    // 归档需要稳定地向前翻页。TQ 对 view_width=1001 这类窗口只返回约两页
    // 就报告 more_data=false；固定使用服务端上限 2000 可避免漏历史。
    constexpr int view_width = 2000;
    if (!ws_ || connection_requests_ >= static_cast<uint64_t>(options_.reconnect_after)) {
        const auto connected = co_await connect();
        if (!connected) {
            co_return std::unexpected(connected.error());
        }
    }
    co_await pace();
    ++request_count_;
    ++connection_requests_;

    const std::string chart_id = make_chart_id();
    tq::SetChart      set_chart;
    set_chart.chart_id       = chart_id;
    set_chart.ins_list       = symbol;
    set_chart.duration       = duration_ns;
    set_chart.view_width     = view_width;
    set_chart.focus_datetime = before_ns;
    set_chart.focus_position = view_width;

    const auto sent = co_await send_json(tq::serialize(tq::Message{std::move(set_chart)}));
    if (!sent) {
        co_return std::unexpected(sent.error());
    }

    std::map<int64_t, KlineBar> collected;
    std::string                 error;
    bool                        more_data          = true;
    bool                        chart_ready        = false;
    int                         ready_frames       = 0;
    int                         stale_peeks        = 0;
    size_t                      previous_collected = 0;

    for (int attempt = 0; attempt < 120; ++attempt) {
        const auto peek = co_await send_json(tq::serialize(tq::Message{tq::PeekMessage{}}));
        if (!peek) {
            error = peek.error();
            break;
        }
        auto frame = co_await read_json();
        if (!frame) {
            error = frame.error();
            break;
        }
        SPDLOG_DEBUG("[TqHist] fetch {} attempt {} aid={}",
                     symbol,
                     attempt,
                     frame->value("aid", std::string{}));
        if (frame->value("aid", std::string{}) != "rtn_data" || !frame->contains("data") ||
            !(*frame)["data"].is_array()) {
            --attempt;
            continue;
        }
        for (const auto& patch : (*frame)["data"]) {
            if (!patch.is_object()) {
                continue;
            }
            if (auto mdhis = patch.find("mdhis_more_data");
                mdhis != patch.end() && mdhis->is_boolean()) {
                more_data = mdhis->get<bool>();
            }
            if (auto charts = patch.find("charts"); charts != patch.end() && charts->is_object()) {
                auto chart = charts->find(chart_id);
                if (chart != charts->end() && chart->is_object()) {
                    const nlohmann::json* state = &(*chart);
                    if (auto nested = chart->find("state");
                        nested != chart->end() && nested->is_object()) {
                        state = &*nested;
                    }
                    if (auto ready = state->find("ready");
                        ready != state->end() && ready->is_boolean()) {
                        chart_ready = ready->get<bool>();
                    }
                    if (auto more = state->find("more_data");
                        more != state->end() && more->is_boolean()) {
                        more_data = more->get<bool>();
                    }
                }
            }
            auto klines = patch.find("klines");
            if (klines == patch.end() || !klines->is_object()) {
                continue;
            }
            auto sym = klines->find(symbol);
            if (sym == klines->end() || !sym->is_object()) {
                continue;
            }
            auto duration = sym->find(std::to_string(duration_ns));
            if (duration == sym->end() || !duration->is_object()) {
                continue;
            }
            auto data = duration->find("data");
            if (data == duration->end() || !data->is_object()) {
                continue;
            }
            for (const auto& [_, value] : data->items()) {
                auto bar = parse_history_bar(value);
                if (bar.datetime > 0 && bar.datetime < before_ns) {
                    collected[bar.datetime] = bar;
                }
            }
        }
        if (!more_data && !collected.empty()) {
            break;
        }
        SPDLOG_DEBUG("[TqHist] fetch {} attempt {} bars={} ready={} more={}",
                     symbol,
                     attempt,
                     collected.size(),
                     chart_ready,
                     more_data);
        if (chart_ready) {
            ++ready_frames;
            if (!collected.empty() || ready_frames >= 2) {
                break;
            }
        } else if (collected.size() >= static_cast<size_t>(view_width)) {
            if (collected.size() == previous_collected) {
                ++stale_peeks;
            } else {
                stale_peeks = 0;
            }
            previous_collected = collected.size();
            if (stale_peeks >= 1) {
                break;
            }
        }
    }

    if (collected.empty() && !error.empty()) {
        co_return std::unexpected(fmt::format("kline history failed: {}", error));
    }

    Page page;
    page.bars.reserve(collected.size());
    for (auto& [_, bar] : collected) {
        page.bars.push_back(bar);
    }
    const bool full_window = collected.size() >= static_cast<size_t>(view_width);
    page.has_more          = !page.bars.empty() && full_window;
    co_return page;
}

asio::awaitable<std::expected<TqHistoryClient::BatchPage, std::string>> TqHistoryClient::fetch_many(
    std::vector<std::string> symbols, int64_t duration_ns, int64_t before_ns, int limit) {
    if (closed_) {
        co_return std::unexpected("history client is closed");
    }
    if (symbols.empty() || duration_ns <= 0 || before_ns <= 0 || limit <= 0) {
        co_return std::unexpected("invalid batch kline history request");
    }
    if (symbols.size() > 200) {
        co_return std::unexpected("too many symbols in one batch request");
    }
    constexpr int view_width = 2000;
    if (!ws_ || connection_requests_ >= static_cast<uint64_t>(options_.reconnect_after)) {
        const auto connected = co_await connect();
        if (!connected) {
            co_return std::unexpected(connected.error());
        }
    }
    co_await pace();
    ++request_count_;
    ++connection_requests_;

    std::string           ins_list;
    std::set<std::string> requested;
    for (const auto& symbol : symbols) {
        if (symbol.empty() || !requested.insert(symbol).second) {
            continue;
        }
        if (!ins_list.empty()) {
            ins_list.push_back(',');
        }
        ins_list += symbol;
    }
    if (requested.empty()) {
        co_return std::unexpected("batch contains no valid symbols");
    }

    const std::string chart_id = make_chart_id();
    tq::SetChart      set_chart;
    set_chart.chart_id       = chart_id;
    set_chart.ins_list       = ins_list;
    set_chart.duration       = duration_ns;
    set_chart.view_width     = view_width;
    set_chart.focus_datetime = before_ns;
    set_chart.focus_position = view_width;
    const auto sent          = co_await send_json(tq::serialize(tq::Message{std::move(set_chart)}));
    if (!sent) {
        co_return std::unexpected(sent.error());
    }

    std::map<std::string, std::map<int64_t, KlineBar>> collected;
    std::string                                        error;
    bool                                               more_data    = true;
    bool                                               chart_ready  = false;
    int                                                ready_frames = 0;

    for (int attempt = 0; attempt < 160; ++attempt) {
        const auto peek = co_await send_json(tq::serialize(tq::Message{tq::PeekMessage{}}));
        if (!peek) {
            error = peek.error();
            break;
        }
        auto frame = co_await read_json();
        if (!frame) {
            error = frame.error();
            break;
        }
        if (frame->value("aid", std::string{}) != "rtn_data" || !frame->contains("data") ||
            !(*frame)["data"].is_array()) {
            --attempt;
            continue;
        }
        for (const auto& patch : (*frame)["data"]) {
            if (!patch.is_object()) {
                continue;
            }
            if (auto mdhis = patch.find("mdhis_more_data");
                mdhis != patch.end() && mdhis->is_boolean()) {
                more_data = mdhis->get<bool>();
            }
            if (auto charts = patch.find("charts"); charts != patch.end() && charts->is_object()) {
                auto chart = charts->find(chart_id);
                if (chart != charts->end() && chart->is_object()) {
                    const nlohmann::json* state = &(*chart);
                    if (auto nested = chart->find("state");
                        nested != chart->end() && nested->is_object()) {
                        state = &*nested;
                    }
                    if (auto ready = state->find("ready");
                        ready != state->end() && ready->is_boolean()) {
                        chart_ready = ready->get<bool>();
                    }
                    if (auto more = state->find("more_data");
                        more != state->end() && more->is_boolean()) {
                        more_data = more->get<bool>();
                    }
                }
            }
            auto klines = patch.find("klines");
            if (klines == patch.end() || !klines->is_object()) {
                continue;
            }
            for (auto sym_it = klines->begin(); sym_it != klines->end(); ++sym_it) {
                if (!requested.contains(sym_it.key()) || !sym_it.value().is_object()) {
                    continue;
                }
                auto duration = sym_it.value().find(std::to_string(duration_ns));
                if (duration == sym_it.value().end() || !duration->is_object()) {
                    continue;
                }
                auto data = duration->find("data");
                if (data == duration->end() || !data->is_object()) {
                    continue;
                }
                auto& target = collected[sym_it.key()];
                for (const auto& [_, value] : data->items()) {
                    auto bar = parse_history_bar(value);
                    if (bar.datetime > 0 && bar.datetime < before_ns) {
                        target[bar.datetime] = bar;
                    }
                }
            }
        }

        bool all_have_data = true;
        for (const auto& symbol : requested) {
            auto found = collected.find(symbol);
            if (found == collected.end() || found->second.empty()) {
                all_have_data = false;
                break;
            }
        }
        if (!more_data && all_have_data) {
            break;
        }
        if (chart_ready) {
            ++ready_frames;
            // chart_ready 可能先于 klines data 到达；多等几帧，避免把
            // 正常历史页误判成空页。
            if (all_have_data || ready_frames >= 10) {
                break;
            }
        }
    }

    if (collected.empty() && !error.empty()) {
        co_return std::unexpected(fmt::format("batch kline history failed: {}", error));
    }

    BatchPage batch;
    for (const auto& symbol : requested) {
        Page page;
        auto found = collected.find(symbol);
        if (found != collected.end()) {
            page.bars.reserve(found->second.size());
            for (auto& [_, bar] : found->second) {
                page.bars.push_back(bar);
            }
            page.has_more = page.bars.size() >= static_cast<std::size_t>(view_width);
        }
        batch.pages.emplace(symbol, std::move(page));
    }
    co_return batch;
}

asio::awaitable<void> TqHistoryClient::close() {
    closed_ = true;
    pace_timer_.cancel();
    disconnect();
    co_return;
}

nlohmann::json TqHistoryClient::stats() const {
    return nlohmann::json{
        {"connected", ws_ != nullptr},
        {"requests", request_count_},
        {"reconnects", reconnects_},
        {"connection_requests", connection_requests_},
        {"host", active_host_},
        {"proxy", active_proxy_.empty() ? "direct" : active_proxy_},
    };
}

} // namespace tqsdk::archive
