#pragma once

#include "tqsdk/base/pch.h"

#include "tqsdk/base/gateway/trading_gateway.h"

namespace tqsdk {

class TqApi;

/// 算法执行器类型。
///
/// - ICEBERG：单档冰山，每次只挂一笔 `display_volume`，成交/撤销后补下一笔；
/// - ENHANCED_ICEBERG：多档并发冰山，同时挂 `levels` 笔，价格逐档向被动方向展开；
/// - TWAP：定时拆单，在 `duration` 内按 `interval` 分片，把总量均匀送出。
enum class AlgoKind : std::uint8_t {
    ICEBERG,
    ENHANCED_ICEBERG,
    TWAP,
};

enum class AlgoPriceMode : std::uint8_t {
    ACTIVE,  ///< 主动价：买用卖一、卖用买一
    PASSIVE, ///< 被动价：买用买一、卖用卖一
};

enum class AlgoStatus : std::uint8_t {
    RUNNING,
    COMPLETED,
    CANCELLED,
    FAILED,
};

std::string_view             to_string(AlgoKind kind) noexcept;
std::string_view             to_string(AlgoStatus status) noexcept;
std::optional<AlgoKind>      parse_algo_kind(std::string_view value) noexcept;
std::optional<AlgoPriceMode> parse_algo_price_mode(std::string_view value) noexcept;

/// 算法任务参数。
///
/// `volume` 是总手数，不是目标净持仓；开平方向由 `offset` 明确指定。算法执行器
/// 不会自动判断账户仓位，调用方应先用 `/pre-insert` 或持仓数据做校验。平仓算法
/// 使用 `Offset::CLOSE`，具体平今/平昨仍由网关按交易所规则拆分。
struct AlgoOrderRequest {
    std::string   symbol;
    Direction     direction = Direction::BUY;
    Offset        offset    = Offset::OPEN;
    std::uint64_t volume    = 0;

    AlgoKind      kind       = AlgoKind::ICEBERG;
    AlgoPriceMode price_mode = AlgoPriceMode::PASSIVE;

    /// 冰山单笔显示量；TWAP 下作为单笔上限（0 表示不限制）。
    std::uint64_t display_volume = 1;
    /// ENHANCED_ICEBERG 的并发档位数，范围 1..5。
    std::uint32_t levels = 2;
    /// 相对基准价的主动偏移（跳）。正数更积极：买加价、卖减价。
    double price_offset_ticks = 0;
    /// TWAP 总时长。
    std::chrono::milliseconds duration{300'000};
    /// TWAP 拆单间隔。
    std::chrono::milliseconds interval{10'000};
    /// 单个任务最多发出的子单数，防止异常行情下无限补单。
    std::uint32_t max_children = 1'000;
};

struct AlgoSnapshot {
    AlgoKind      kind   = AlgoKind::ICEBERG;
    AlgoStatus    status = AlgoStatus::RUNNING;
    std::string   symbol;
    Direction     direction       = Direction::BUY;
    Offset        offset          = Offset::OPEN;
    std::uint64_t target_volume   = 0;
    std::uint64_t filled_volume   = 0;
    std::uint64_t children_sent   = 0;
    std::uint64_t active_volume   = 0;
    std::uint32_t active_children = 0;
    std::int64_t  elapsed_ms      = 0;
    std::string   message;
};

void to_json(nlohmann::json& j, const AlgoSnapshot& snapshot);

/// 单账户算法任务。由 TqApi update hook 驱动，TWAP 额外使用 steady_timer 唤醒。
///
/// 线程模型与 TargetPosTask 一致：任务必须在 TqApi 所在的 executor 线程创建、
/// 查询和销毁。`cancel()` 可从同一 strand 的 HTTP handler 调用；内部状态用
/// mutex/atomic 保护，快照可在更新线程读取。
class AlgoOrderTask {
public:
    explicit AlgoOrderTask(TqApi& api, AlgoOrderRequest request);
    ~AlgoOrderTask();

    AlgoOrderTask(const AlgoOrderTask&)            = delete;
    AlgoOrderTask& operator=(const AlgoOrderTask&) = delete;

    void         cancel();
    bool         active() const;
    AlgoSnapshot snapshot() const;

private:
    struct State;
    static void on_update(const std::shared_ptr<State>& state);
    static void arm_timer(const std::shared_ptr<State>& state);
    static void finish(const std::shared_ptr<State>& state, AlgoStatus status, std::string message);
    std::shared_ptr<State> state_;
};

} // namespace tqsdk
