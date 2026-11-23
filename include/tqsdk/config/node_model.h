#pragma once

#include "tqsdk/config/common.h"

#include "tqsdk/base/util/audit.h"
#include "tqsdk/base/util/runtime.h"
#include "tqsdk/node/data/continuous_table.h"
#include "tqsdk/node/data/kline_store.h"
#include "tqsdk/node/data/tick_store.h"
#include "tqsdk/node/instrument/instrument_catalog.h"

namespace tqsdk {

struct ServeAuth {
    bool        enabled = false;
    std::string token;
    std::string token_env         = "TQSDK_SERVE_TOKEN";
    bool        allow_query_token = true;
    bool        exempt_healthz    = true;
    /// Browser/Tauri origins allowed to call the loopback REST API. Keep this
    /// list explicit; wildcard CORS is intentionally not supported.
    std::vector<std::string> allowed_origins = {
        "tauri://localhost",
        "http://tauri.localhost",
        "https://tauri.localhost",
        "http://127.0.0.1:5173",
        "http://localhost:5173",
    };
};

struct ServeWs {
    std::string               path = "/stream";
    std::chrono::milliseconds heartbeat_interval{std::chrono::seconds(30)};
    std::size_t               max_clients               = 256;
    std::size_t               max_queue                 = 1024;
    std::size_t               max_queue_bytes           = 16u * 1024u * 1024u;
    std::size_t               slow_consumer_close_after = 2'048;
    std::chrono::milliseconds coalesce{0};
    /// 默认发送 binary MessagePack；客户端也可用 ?encoding=msgpack 覆盖。
    bool binary = false;
};

struct ServeConfig {
    std::string              bind = "127.0.0.1";
    uint16_t                 port = 8080;
    std::vector<std::string> symbols;
    ServeAuth                auth;
    ServeWs                  ws;
};

/// node 侧统一缓存配置；kline/tick 默认共用 cache.file。
struct CacheConfig {
    std::string               file = std::string(constants::kDefaultMarketCacheFile);
    InstrumentCatalog::Config instruments;
    KlineStore::Config        kline;
    TickStore::Config         tick;
    ContinuousTableConfig     continuous;
};

struct HistoryConfig {
    std::string endpoint      = {};
    std::string token         = {};
    bool        archive_first = true;
    bool        tq_fallback   = true;
};

/// node live tick 转发到 archive 的批量 sink。
struct TickSinkConfig {
    bool        enabled           = false;
    std::string endpoint          = {};
    std::string token             = {};
    std::size_t batch_size        = 500;
    int         flush_interval_ms = 1000;
    std::size_t max_queue         = 200000;
};

struct NodeConfig {
    struct AccountEndpoint {
        std::string id;
        IpcConfig   ipc;
    };
    std::vector<AccountEndpoint> accounts;
    std::string                  primary_account;

    ServeConfig    serve;
    CacheConfig    cache;
    HistoryConfig  history;
    TickSinkConfig tick_sink;
    audit::Options audit;
    RuntimeConfig  runtime;
};

} // namespace tqsdk
