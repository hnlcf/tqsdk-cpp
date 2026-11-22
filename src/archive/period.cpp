#include "tqsdk/archive/period.h"

#include <ctime>

namespace tqsdk::archive {

const ArchivePeriod* find_period(std::string_view id) {
    for (const auto& period : kArchivePeriods) {
        if (period.id == id) {
            return &period;
        }
    }
    return nullptr;
}

int64_t period_duration(std::string_view id) {
    const auto* period = find_period(id);
    return period == nullptr ? 0 : period->duration_ns;
}

std::optional<int64_t> derived_source_duration(int64_t target_duration_ns) {
    if (target_duration_ns == period_duration("10m")) {
        return period_duration("5m");
    }
    if (target_duration_ns == period_duration("1M")) {
        // TQ 免费 MD 不支持 1M（服务端会断开）；用 1d 按自然月派生。
        return period_duration("1d");
    }
    if (target_duration_ns == period_duration("3M") ||
        target_duration_ns == period_duration("12M")) {
        return period_duration("1M");
    }
    return std::nullopt;
}

namespace {

constexpr int64_t kCstOffsetNs = 8LL * 60 * 60 * 1'000'000'000LL;

int64_t cst_year_month(int64_t datetime_ns) {
    const auto seconds = static_cast<std::time_t>((datetime_ns + kCstOffsetNs) / 1'000'000'000LL);
    std::tm    tm{};
    if (::gmtime_r(&seconds, &tm) == nullptr) {
        return 0;
    }
    return static_cast<int64_t>(tm.tm_year) * 12 + tm.tm_mon;
}

int64_t group_key(int64_t target_duration_ns, int64_t datetime_ns) {
    if (target_duration_ns == period_duration("1M")) {
        return cst_year_month(datetime_ns);
    }
    if (target_duration_ns == period_duration("3M")) {
        const auto ym = cst_year_month(datetime_ns);
        return ym / 3;
    }
    if (target_duration_ns == period_duration("12M")) {
        return cst_year_month(datetime_ns) / 12;
    }
    return datetime_ns / target_duration_ns;
}

KlineBar aggregate(const std::vector<KlineBar>& source,
                   std::size_t                  begin,
                   std::size_t                  end,
                   int64_t                      bucket_datetime) {
    KlineBar out = source[begin];
    out.datetime = bucket_datetime;
    for (std::size_t i = begin + 1; i < end; ++i) {
        const auto& bar = source[i];
        out.high        = std::max(out.high, bar.high);
        out.low         = std::min(out.low, bar.low);
        out.close       = bar.close;
        out.volume += bar.volume;
        out.close_oi = bar.close_oi;
    }
    return out;
}

} // namespace

std::expected<std::vector<KlineBar>, std::string> derive_bars(int64_t target_duration_ns,
                                                              std::vector<KlineBar> source_bars) {
    if (!derived_source_duration(target_duration_ns).has_value()) {
        return std::unexpected("period is not derivable by the archive");
    }
    if (source_bars.empty()) {
        return std::vector<KlineBar>{};
    }

    std::sort(source_bars.begin(), source_bars.end(), [](const KlineBar& a, const KlineBar& b) {
        return a.datetime < b.datetime;
    });

    std::vector<KlineBar> out;
    out.reserve(source_bars.size());
    std::size_t begin = 0;
    while (begin < source_bars.size()) {
        const int64_t key = group_key(target_duration_ns, source_bars[begin].datetime);
        std::size_t   end = begin + 1;
        while (end < source_bars.size() &&
               group_key(target_duration_ns, source_bars[end].datetime) == key) {
            ++end;
        }
        // 月/季/年周期以组内第一根源 bar 的起始时间为归档时间，保留源数据语义。
        out.push_back(aggregate(source_bars, begin, end, source_bars[begin].datetime));
        begin = end;
    }
    return out;
}

} // namespace tqsdk::archive
