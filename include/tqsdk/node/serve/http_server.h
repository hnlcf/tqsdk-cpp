#pragma once

#include "tqsdk/base/pch.h"

#include "tqsdk/base/constants.h"
#include "tqsdk/node/data/continuous_table.h"

#include "tqsdk/base/util/audit.h"
#include "tqsdk/node/api/tqapi.h"
#include "tqsdk/node/instrument/instrument_catalog.h"
#include "tqsdk/node/multiaccount/multi_account_manager.h"
#include "tqsdk/node/serve/account_router.h"
#include "tqsdk/node/serve/router.h"
#include "tqsdk/node/serve/task_registry.h"
#include "tqsdk/node/serve/ws_stream.h"
#include "tqsdk/node/trading/algo_tasks.h"
#include "tqsdk/node/trading/order_tasks.h"

#include <boost/beast/core.hpp>
#include <boost/beast/http.hpp>
#include <boost/beast/version.hpp>

namespace tqsdk {
class TickStore;
namespace serve {

namespace beast = boost::beast;
namespace http  = boost::beast::http;
namespace net   = boost::asio;
using tcp       = boost::asio::ip::tcp;

/// /catalog/instruments 的查询参数（全部用字符串接收再解析，兼容 ?limit=100）。
struct CatalogQuery {
    std::string classes;
    std::string exchange;
    std::string product;
    std::string q;
    std::string underlying;
    std::string include_expired;
    std::string limit;
    std::string offset;
};
inline void from_json(const json& j, CatalogQuery& q) {
    q.classes         = j.value("classes", std::string{});
    q.exchange        = j.value("exchange", std::string{});
    q.product         = j.value("product", std::string{});
    q.q               = j.value("q", std::string{});
    q.underlying      = j.value("underlying", std::string{});
    q.include_expired = j.value("include_expired", std::string{});
    q.limit           = j.value("limit", std::string{});
    q.offset          = j.value("offset", std::string{});
}

/// 执行任务 REST 配置。
struct TargetTaskRequest {
    std::string   symbol;
    std::int64_t  target_volume = 0;
    std::string   mode          = "ACTIVE";
    std::uint64_t max_volume    = 0;
};
inline void from_json(const json& j, TargetTaskRequest& r) {
    r.symbol        = j.value("symbol", std::string{});
    r.target_volume = j.value("target_volume", std::int64_t{0});
    r.mode          = j.value("mode", std::string{"ACTIVE"});
    r.max_volume    = j.value("max_volume", std::uint64_t{0});
}

struct OrderTaskRequest {
    InsertOrderReq order;
};
inline void from_json(const json& j, OrderTaskRequest& r) {
    r.order = j.value("order", InsertOrderReq{});
}

/// 算法任务配置；`order` 提供合约、方向、开平与总量。
struct AlgoTaskRequest {
    InsertOrderReq order;
    std::string    algo               = "ICEBERG";
    std::string    price_mode         = "PASSIVE";
    std::uint64_t  display_volume     = 1;
    std::uint32_t  levels             = 2;
    std::uint32_t  duration_sec       = 300;
    std::uint32_t  interval_sec       = 10;
    double         price_offset_ticks = 0;
    std::uint32_t  max_children       = 1000;
};
inline void from_json(const json& j, AlgoTaskRequest& r) {
    r.order              = j.value("order", InsertOrderReq{});
    r.algo               = j.value("algo", std::string{"ICEBERG"});
    r.price_mode         = j.value("price_mode", std::string{"PASSIVE"});
    r.display_volume     = j.value("display_volume", std::uint64_t{1});
    r.levels             = j.value("levels", std::uint32_t{2});
    r.duration_sec       = j.value("duration_sec", std::uint32_t{300});
    r.interval_sec       = j.value("interval_sec", std::uint32_t{10});
    r.price_offset_ticks = j.value("price_offset_ticks", 0.0);
    r.max_children       = j.value("max_children", std::uint32_t{1000});
}

struct RiskRuleRequest {
    std::string              type;
    std::uint64_t            limit = 0;
    std::vector<std::string> symbols;
    std::uint64_t            window_ms = 1000;
};
inline void from_json(const json& j, RiskRuleRequest& r) {
    r.type      = j.value("type", std::string{});
    r.limit     = j.value("limit", std::uint64_t{0});
    r.symbols   = j.value("symbols", std::vector<std::string>{});
    r.window_ms = j.value("window_ms", std::uint64_t{1000});
}

struct FlattenRequest {
    std::string symbol;
};
inline void from_json(const nlohmann::json& j, FlattenRequest& r) {
    r.symbol = j.value("symbol", std::string{});
}

/// 动态账户创建（POST /accounts）。只接受本机 loopback 的 gateway IPC 端点。
struct DynamicIpcRequest {
    std::string   transport = "tcp";
    std::string   tcp_host  = "127.0.0.1";
    uint16_t      tcp_port  = 0;
    std::string   socket;
    std::string   encoding              = "msgpack";
    std::uint32_t handshake_timeout_ms  = 5000;
    std::uint32_t heartbeat_interval_ms = 5000;
    std::uint32_t heartbeat_timeout_ms  = 15000;
};
inline void from_json(const json& j, DynamicIpcRequest& r) {
    r.transport             = j.value("transport", std::string{"tcp"});
    r.tcp_host              = j.value("tcp_host", std::string{"127.0.0.1"});
    r.tcp_port              = j.value("tcp_port", std::uint16_t{0});
    r.socket                = j.value("socket", std::string{});
    r.encoding              = j.value("encoding", std::string{"msgpack"});
    r.handshake_timeout_ms  = j.value("handshake_timeout_ms", std::uint32_t{5000});
    r.heartbeat_interval_ms = j.value("heartbeat_interval_ms", std::uint32_t{5000});
    r.heartbeat_timeout_ms  = j.value("heartbeat_timeout_ms", std::uint32_t{15000});
}

struct DynamicAccountRequest {
    std::string       id;
    std::string       label;
    DynamicIpcRequest ipc;
};
inline void from_json(const json& j, DynamicAccountRequest& r) {
    r.id    = j.value("id", std::string{});
    r.label = j.value("label", std::string{});
    if (j.contains("ipc") && j["ipc"].is_object()) {
        r.ipc = j["ipc"].get<DynamicIpcRequest>();
    }
}

/// 结算单查询参数（密码等敏感字段不允许出现在 query）。
struct SettlementQuery {
    std::string account;
    std::string trading_day;
};
inline void from_json(const json& j, SettlementQuery& q) {
    q.account     = j.value("account", std::string{});
    q.trading_day = j.value("trading_day", std::string{});
}

struct SettlementConfirmRequest {
    std::string trading_day;
};
inline void from_json(const json& j, SettlementConfirmRequest& q) {
    q.trading_day = j.value("trading_day", std::string{});
}

/// 银行余额查询。密码只放在 POST body，不进入 URL 或访问日志。
struct BankBalanceRequest {
    std::string bank_id;
    std::string bank_branch_id;
    std::string bank_account;
    std::string bank_password;
    std::string id_card_type = "1";
    std::string id_card_no;
    std::string customer_name;
    std::string currency_id = "CNY";
};
inline void from_json(const json& j, BankBalanceRequest& q) {
    q.bank_id        = j.value("bank_id", std::string{});
    q.bank_branch_id = j.value("bank_branch_id", std::string{});
    q.bank_account   = j.value("bank_account", std::string{});
    q.bank_password  = j.value("bank_password", std::string{});
    q.id_card_type   = j.value("id_card_type", std::string{"1"});
    q.id_card_no     = j.value("id_card_no", std::string{});
    q.customer_name  = j.value("customer_name", std::string{});
    q.currency_id    = j.value("currency_id", std::string{"CNY"});
}

/// 银期转账提交。payment/bank password 只在请求体；idempotency_key 由客户端生成。
struct TransferRequest {
    std::string direction;
    std::string bank_id;
    std::string bank_branch_id;
    std::string bank_account;
    std::string bank_password;
    double      amount = 0.0;
    std::string customer_name;
    std::string id_card_type = "1";
    std::string id_card_no;
    std::string currency_id = "CNY";
    std::string idempotency_key;
};
inline void from_json(const json& j, TransferRequest& q) {
    q.direction       = j.value("direction", std::string{});
    q.bank_id         = j.value("bank_id", std::string{});
    q.bank_branch_id  = j.value("bank_branch_id", std::string{});
    q.bank_account    = j.value("bank_account", std::string{});
    q.bank_password   = j.value("bank_password", std::string{});
    q.amount          = j.value("amount", 0.0);
    q.customer_name   = j.value("customer_name", std::string{});
    q.id_card_type    = j.value("id_card_type", std::string{"1"});
    q.id_card_no      = j.value("id_card_no", std::string{});
    q.currency_id     = j.value("currency_id", std::string{"CNY"});
    q.idempotency_key = j.value("idempotency_key", std::string{});
}

/// 转账流水查询；bank_id 可留空。
struct TransferSerialQuery {
    std::string account;
    std::string bank_id;
};
inline void from_json(const json& j, TransferSerialQuery& q) {
    q.account = j.value("account", std::string{});
    q.bank_id = j.value("bank_id", std::string{});
}

/// 账户选择查询参数：`?account=default`。
struct AccountQuery {
    std::string account;
};
inline void from_json(const json& j, AccountQuery& q) {
    q.account = j.value("account", std::string{});
}

/// `/kline/{symbol}/{duration_ns}?adjust=forward|back&before=<ns>&limit=<n>`。
/// 不带 before 返回实时窗口；带 before 返回严格早于该时间的历史分页。
/// 仅 `KQ.m@...` 主连的 1d K 线支持复权。
struct KlineQuery {
    std::string adjust;
    std::string width;
    std::string before;
    std::string limit;
};
inline void from_json(const json& j, KlineQuery& q) {
    q.adjust = j.value("adjust", std::string{});
    q.width  = j.value("width", std::string{});
    q.before = j.value("before", std::string{});
    q.limit  = j.value("limit", std::string{});
}

/// `/ticks/{symbol}` 查询参数；`source=cache` 从 TickStore 读取历史。
struct TickQuery {
    std::string limit;
    std::string source;
};
inline void from_json(const json& j, TickQuery& q) {
    q.limit  = j.value("limit", std::string{});
    q.source = j.value("source", std::string{});
}

/// `/option/analytics/{underlying}` 的估值查询参数。
struct OptionAnalyticsQuery {
    std::string spot;
    std::string rate;
    std::string dividend;
    std::string vol;
    std::string window;
    std::string model;
    std::string steps;
};
inline void from_json(const json& j, OptionAnalyticsQuery& q) {
    q.spot     = j.value("spot", std::string{});
    q.rate     = j.value("rate", std::string{});
    q.dividend = j.value("dividend", std::string{});
    q.vol      = j.value("vol", std::string{});
    q.window   = j.value("window", std::string{});
    q.model    = j.value("model", std::string{});
    q.steps    = j.value("steps", std::string{});
}

/// `/quotes?symbols=A,B,C` 的批量行情查询参数。
struct QuoteBatchQuery {
    std::string symbols;
};
inline void from_json(const json& j, QuoteBatchQuery& q) {
    q.symbols = j.value("symbols", std::string{});
}

/// 对外 HTTP/WS 认证。token 从环境变量读取后由调用方填入，避免把密钥写进 TOML。
struct AuthOptions {
    bool        enabled = false;
    std::string token;
    bool        allow_query_token = true; ///< 浏览器 WebSocket 无法设置 Authorization
    bool        exempt_healthz    = true; ///< 仅放行 /healthz
    /// Tauri/浏览器 WebView 的显式来源白名单；不配置 wildcard。
    std::vector<std::string> allowed_origins = {
        "tauri://localhost",
        "http://tauri.localhost",
        "https://tauri.localhost",
        "http://127.0.0.1:5173",
        "http://localhost:5173",
    };
};

/// HttpServer —— 对外暴露的只读 + 下单 REST 接口（node 进程 serve 层）。
///
/// 这是"两进程架构"里 node 进程对外的服务边界：策略/前端通过 HTTP 拉取
/// node 内存截面（core 层 DataManager），或提交下单/撤单。serve 层直接读
/// core（同一进程内、同一 io_context 线程），**不引入额外 IPC**。
///
/// 路由（全部返回 JSON，UTF-8）：
///   GET    /healthz                       -> {"ok":true}
///   GET    /quote/{symbol}                -> Quote 快照（不存在则空占位并触发订阅）
///   GET    /kline/{symbol}/{duration_ns}  -> {"symbol","duration_ns","bars":[...]}
///   GET    /kline-cache/status             -> SQLite K 线缓存状态
///   GET    /account                       -> Account 快照
///   GET    /orders                        -> {"orders":{oid: Order,...}}
///   GET    /trades                        -> {"trades":{tid: Trade,...}}
///   GET    /positions                     -> {"positions":{symbol: Position,...}}
///   POST   /order   (body: InsertOrderReq JSON)  -> {"success","order_id","error"}
///   DELETE /order/{id}                    -> {"success","order_id","error"}
///   GET    /stream (WebSocket upgrade)    -> 实时 diff 推送（见 WebSocketHub）
///
/// 关键约定与易忽视细节：
///   - **双 executor**：I/O（accept/socket）在 io_ex 上，可为每连接分配 strand；
///     路由 handler 在 data_ex（node 中为 core strand）上执行。`session()` 在进入
///     handler 前 dispatch 到 data_ex，写回前切回连接 executor。
///     处理函数在构造响应 JSON 时对 data() 做**同步**读取并立即拷贝成 JSON，
///     不在 co_await 之间持有 data() 内部引用（下单会 co_await，故读与写分离）。
///   - TqApi::insert_order 会 co_await 网关 ack；这期间 io_context 继续处理
///     其它请求与行情，安全。
///   - 订阅语义：GET /quote 首次访问会触发一次订阅（get_quote 内部保证）。
///     要"curl 即有数据"，建议 node 启动时按配置预订阅（见 node 配置 symbols）。
///   - 请求体上限 kMaxBody（默认 1MB），防止恶意大包。
///   - 所有错误以 4xx/5xx + {"error": "..."} 返回，不抛到顶层。
class HttpServer {
public:
    /// api 与 executor 均由调用方持有，生命周期需覆盖本对象。
    /// ws_options 控制同一端口上的 WebSocket `/stream` 升级路由。
    /// 兼容构造：I/O 与数据处理使用同一 executor（单线程/测试）。
    HttpServer(TqApi*                      api,
               asio::any_io_executor       ex,
               WsOptions                   ws_options = {},
               InstrumentCatalog*          catalog    = nullptr,
               MultiAccountManager*        accounts   = nullptr,
               TickStore*                  tick_store = nullptr,
               AuthOptions                 auth       = {},
               std::shared_ptr<audit::Log> audit      = nullptr,
               ContinuousTable*            continuous = nullptr,
               asio::io_context*           io_context = nullptr);

    /// 双 executor 构造：
    ///   - io_ex      ：accept / socket 读写（可跨多线程、每连接一条 strand）
    ///   - data_ex    ：路由 handler / DataManager 访问（node 中传 core strand）
    /// 所有跨 executor 切换在 session() 内显式 dispatch，保证数据面串行。
    HttpServer(TqApi*                      api,
               asio::any_io_executor       io_ex,
               WsOptions                   ws_options,
               asio::any_io_executor       data_ex,
               InstrumentCatalog*          catalog    = nullptr,
               MultiAccountManager*        accounts   = nullptr,
               TickStore*                  tick_store = nullptr,
               AuthOptions                 auth       = {},
               std::shared_ptr<audit::Log> audit      = nullptr,
               ContinuousTable*            continuous = nullptr,
               asio::io_context*           io_context = nullptr);

    ~HttpServer();

    /// 绑定并监听 addr:port；开始 accept 循环（后台协程）。
    /// 失败通过 ServeError 返回，不抛异常；需在 io_context.run() 之前调用。
    ServeResult<void> listen(const std::string& address, uint16_t port) noexcept;

    /// 停止监听并关闭 acceptor（幂等）。
    void stop() noexcept;

    /// 实际监听的端口（port=0 时由系统分配，可通过此值读取）。listen 后有效。
    uint16_t port() const noexcept { return port_; }

    /// Stop and remove the lazily-created hub for an account. Safe to call from
    /// a control thread; connected clients are shut down. The primary hub is
    /// retained because HttpServer still owns the primary TqApi.
    void drop_account_hub(std::string_view account_id);

private:
    asio::awaitable<void> accept_loop();
    asio::awaitable<void> session(tcp::socket sock);

    /// 处理单个已解析请求，返回响应。内部委托给 router_ 做路由分发。
    asio::awaitable<http::response<http::string_body>> handle(http::request<http::string_body> req,
                                                              std::string peer);

    bool authorized(const http::request<http::string_body>& req) const;

    /// 便捷：构造 JSON 响应。
    http::response<http::string_body>
    make_json_response(http::status code, const nlohmann::json& body, unsigned version);

    /// 注册全部路由（构造时调用一次）。
    void                      setup_routes();
    ServeResult<AccountScope> account_scope(std::string_view account_id) noexcept;
    ServeResult<TqApi*>       account_api(std::string_view account_id) noexcept;

    /// Lazily create/select the hub for a resolved account. Hubs are created on
    /// data_ex_ so the map is serialized with client/subscription mutations.
    std::shared_ptr<WebSocketHub> ensure_ws_hub(const AccountScope& scope);

    /// Aggregate WS queue/slow-consumer metrics for `/metrics`.
    nlohmann::json ws_metrics_json() const;

    /// 路由 handler 集合；把大 lambda 从 setup_routes 中移出。
    struct RouteHandlers;
    std::shared_ptr<RouteHandlers> route_handlers_;

    TqApi*               api_;
    MultiAccountManager* accounts_   = nullptr;
    TickStore*           tick_store_ = nullptr;
    InstrumentCatalog*   catalog_    = nullptr;
    AccountRouter        account_router_;
    AuthOptions          auth_;
    bool                 origin_allowed(std::string_view origin) const;
    void apply_cors_origin(std::string_view origin, http::response<http::string_body>& res) const;
    void apply_cors(const http::request<http::string_body>& req,
                    http::response<http::string_body>&      res) const;
    std::shared_ptr<audit::Log> audit_;
    ContinuousTable*            continuous_   = nullptr;
    asio::io_context*           io_context_   = nullptr;
    std::string                 bind_address_ = "127.0.0.1";

    std::unordered_map<std::string, TaskRegistry> task_registries_;

    asio::any_io_executor                                          io_ex_;
    asio::any_io_executor                                          data_ex_;
    tcp::acceptor                                                  acceptor_;
    uint16_t                                                       port_{0};
    std::atomic<bool>                                              stopped_{false};
    Router                                                         router_;
    std::shared_ptr<WebSocketHub>                                  ws_;
    mutable std::mutex                                             ws_hubs_mu_;
    std::unordered_map<std::string, std::shared_ptr<WebSocketHub>> ws_hubs_;

    static constexpr std::size_t kMaxBody = constants::kMaxHttpBodyBytes;
};

} // namespace serve
} // namespace tqsdk
