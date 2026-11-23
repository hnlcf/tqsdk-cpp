#pragma once

#include "tqsdk/base/domain/kline.h"
#include "tqsdk/base/pch.h"

#include <boost/asio/ssl.hpp>
#include <boost/beast/ssl.hpp>
#include <boost/beast/websocket.hpp>
#include <boost/beast/websocket/ssl.hpp>

namespace tqsdk::archive {

namespace asio = boost::asio;

/// 一条长期复用的 TQ 历史行情连接。
///
/// 与 TqMdGateway::fetch_kline_history 的短连接不同，backfill 会在同一条
/// TLS/WebSocket 连接上连续发送 set_chart，避免为每一页重新建连而触发上游
/// IP 限流。每次请求使用新的 chart_id；达到 `reconnect_after` 次请求后主动
/// 重连，避免服务端保留过多 chart 状态。
class TqHistoryClient {
public:
    struct Proxy {
        std::string name;
        std::string type = "http";
        std::string host = "127.0.0.1";
        uint16_t    port = 10809;
        std::string username;
        std::string password;
    };

    struct Options {
        std::string              host = "free-openmd.shinnytech.com";
        std::string              port = "443";
        std::string              path = "/t/md/front/mobile";
        std::string              ca_file;
        std::vector<std::string> fallback_hosts;
        int                      request_interval_ms  = 500;
        int                      reconnect_after      = 200;
        int                      read_timeout_seconds = 10;
        std::vector<Proxy>       proxies;
        std::size_t              proxy_index = 0;
    };

    TqHistoryClient(asio::any_io_executor ex, Options options);
    ~TqHistoryClient();

    TqHistoryClient(const TqHistoryClient&)            = delete;
    TqHistoryClient& operator=(const TqHistoryClient&) = delete;

    struct Page {
        std::vector<KlineBar> bars;
        bool                  has_more = false;
    };

    /// 拉取早于 before_ns 的 limit 条 bar。连接由客户端复用。
    asio::awaitable<std::expected<Page, std::string>>
    fetch(std::string symbol, int64_t duration_ns, int64_t before_ns, int limit);

    struct BatchPage {
        std::map<std::string, Page> pages;
    };

    /// 以一个 set_chart(ins_list="s1,s2,...") 请求同周期多个合约。
    /// TQ 会按第一个合约的交易时间轴对齐其余合约，只应在相同时段分组调用。
    asio::awaitable<std::expected<BatchPage, std::string>>
    fetch_many(std::vector<std::string> symbols, int64_t duration_ns, int64_t before_ns, int limit);

    asio::awaitable<void> close();

    nlohmann::json stats() const;

private:
    using tcp_socket = boost::asio::ip::tcp;
    using ssl_stream = boost::asio::ssl::stream<tcp_socket::socket>;
    using ws_stream  = boost::beast::websocket::stream<ssl_stream>;

    asio::awaitable<std::expected<void, std::string>> connect();
    void                                              disconnect() noexcept;
    asio::awaitable<std::expected<void, std::string>> send_json(const nlohmann::json& command);
    asio::awaitable<std::expected<nlohmann::json, std::string>> read_json();
    std::string                                                 make_chart_id();
    asio::awaitable<void>                                       pace();

    asio::any_io_executor      ex_;
    Options                    options_;
    std::vector<std::string>   hosts_;
    std::size_t                host_index_  = 0;
    std::size_t                proxy_index_ = 0;
    std::string                active_host_;
    std::string                active_proxy_;
    asio::ssl::context         ssl_ctx_;
    std::unique_ptr<ws_stream> ws_;
    boost::beast::flat_buffer  buffer_;
    asio::steady_timer         pace_timer_;
    int64_t                    last_request_ns_     = 0;
    uint64_t                   request_count_       = 0;
    uint64_t                   connection_requests_ = 0;
    uint64_t                   reconnects_          = 0;
    uint64_t                   connect_generation_  = 0;
    bool                       closed_              = false;
};

} // namespace tqsdk::archive
