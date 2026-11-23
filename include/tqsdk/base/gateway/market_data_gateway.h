#pragma once

#include "tqsdk/base/pch.h"

#include "tqsdk/base/channel/channel.h"
#include "tqsdk/base/domain/kline.h"
#include "tqsdk/base/gateway/history_provider.h"

namespace tqsdk {

/// 行情网关向上游(TqApi)推送的统一事件。
/// 网关不负责解析/落库，只把"与原协议同构的 JSON diff"塞进 payload，
/// 由 TqApi 的后台协程统一交给 DiffMergeEngine 合并。
struct MarketDataEvent {
    enum class Kind : uint8_t {
        Diff,         // payload 是一条行情 diff（quotes / klines 等）
        Kline,        // payload 是 kline diff（保留，便于上游区分）
        Disconnected, // 与服务器断开，payload 可忽略
        Error,        // 网关内部错误，error_msg 有效
    } kind;

    nlohmann::json payload;   // 与原协议同构的 JSON
    std::string    error_msg; // Kind::Error 时有效
};

/// MarketDataGateway 是行情网关的抽象接口，所有行情网关都必须继承自此类。
///
/// 契约：
///   - start()/stop() 的生命周期由 TqApi 控制；stop() 应关闭 output() 通道，
///     使 TqApi 的 md_loop 以 nullopt 正常退出。
///   - 网关只负责"把 diff 推入 output()"，不解析、不落库，合并统一在 TqApi 做。
///   - 阶段 0~3 是单线程 io_context，网关不得跨线程直接操作 Channel 内部状态。
class MarketDataGateway : public HistoryProvider {
public:
    virtual ~MarketDataGateway() = default;

    virtual asio::awaitable<void> start() = 0;
    virtual asio::awaitable<void> stop()  = 0;

    virtual asio::awaitable<void> subscribe(const std::vector<std::string>& symbols) = 0;

    // 订阅 K 线（序列）。duration_ns 为纳秒周期，view_width 为期望根数。
    // 默认空实现：不支持 K 线的网关（如 mock/简单网关）无需覆写即可继续工作；
    // 需要 K 线的网关（如 TqMdGateway）覆写并通过 output() 推送 kline diff。
    virtual asio::awaitable<void>
    subscribe_kline(const std::string& symbol, int64_t duration_ns, int view_width) {
        (void)symbol;
        (void)duration_ns;
        (void)view_width;
        co_return;
    }

    /// 拉取一页早于 before_ns 的历史 K 线。与实时订阅分离，不得改变 live
    /// KlineStream 的窗口。默认不支持；TqMdGateway / RemoteMdGateway 覆写。
    virtual asio::awaitable<KlineHistoryResult> fetch_kline_history(const std::string& symbol,
                                                                    int64_t            duration_ns,
                                                                    int64_t            before_ns,
                                                                    int                limit) {
        (void)symbol;
        (void)duration_ns;
        (void)before_ns;
        (void)limit;
        co_return std::unexpected(std::string("kline history is not supported by this gateway"));
    }

    // 释放某条 IPC 连接（node）持有的订阅。与 subscribe 对称：
    //   - symbols : 该连接订阅过的合约；
    //   - klines  : 该连接订阅过的 K 线序列 (symbol, duration_ns)。
    // 网关按引用计数处理：仅当某 symbol / K 线不再被任何连接需要时才真正停止推送。
    // 注意：天勤行情协议不支持"软退订"，本网关收到 release 后只是"本地不再认为需要"，
    //      从而在投递前丢弃对应 diff 并可能停止 peek；不会向服务器发退订指令。
    // 默认空实现：无状态/多路独立订阅的网关无需覆写。
    virtual asio::awaitable<void>
    release(const std::vector<std::string>&                     symbols,
            const std::vector<std::pair<std::string, int64_t>>& klines) {
        (void)symbols;
        (void)klines;
        co_return;
    }

    // 网关内部将收到的行情 diff 推入此通道；TqApi 的后台 md_loop 从此消费。
    virtual Channel<MarketDataEvent>& output() = 0;

    // 可选指标；无指标的网关返回空 object。
    virtual nlohmann::json metrics() const { return nlohmann::json::object(); }
};
} // namespace tqsdk
