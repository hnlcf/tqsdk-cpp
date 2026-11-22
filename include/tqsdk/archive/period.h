#pragma once

#include "tqsdk/base/domain/kline.h"
#include "tqsdk/base/pch.h"

namespace tqsdk::archive {

/// 归档周期定义。周期值直接使用 TQ 协议的 duration_ns。
struct ArchivePeriod {
    std::string_view id;
    int64_t          duration_ns;
    bool             native; ///< false 表示必须由本地派生
};

inline constexpr std::array<ArchivePeriod, 15> kArchivePeriods{{
    {"1m", 60'000'000'000LL, true},
    {"5m", 300'000'000'000LL, true},
    {"10m", 600'000'000'000LL, false},
    {"15m", 900'000'000'000LL, true},
    {"30m", 1'800'000'000'000LL, true},
    {"1h", 3'600'000'000'000LL, true},
    {"2h", 7'200'000'000'000LL, true},
    {"4h", 14'400'000'000'000LL, true},
    {"1d", 86'400'000'000'000LL, true},
    {"3d", 259'200'000'000'000LL, true},
    {"1w", 604'800'000'000'000LL, true},
    {"2w", 1'209'600'000'000'000LL, true},
    {"1M", 2'592'000'000'000'000LL, false},
    {"3M", 7'776'000'000'000'000LL, false},
    {"12M", 31'104'000'000'000'000LL, false},
}};

const ArchivePeriod* find_period(std::string_view id);
/// 未知周期返回 0。
int64_t period_duration(std::string_view id);

/// 派生周期对应的上游源周期；原生周期返回 std::nullopt。
std::optional<int64_t> derived_source_duration(int64_t target_duration_ns);

/// 将源 K 线聚合到目标周期。仅支持 10m / 3M / 12M。
/// 输入按 datetime 升序或乱序均可；输出按 datetime 升序。
std::expected<std::vector<KlineBar>, std::string> derive_bars(int64_t target_duration_ns,
                                                              std::vector<KlineBar> source_bars);

} // namespace tqsdk::archive
