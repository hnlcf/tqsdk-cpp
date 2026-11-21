#include "tqsdk/base/domain/enum_util.h"
#include "tqsdk/base/types.h"
#include "tqsdk/node/data/diff_merge_engine.h"
#include "tqsdk/node/data/field_table.h"

namespace tqsdk {

void DiffMergeEngine::merge_klines(const nlohmann::json& klines) {
    if (!klines.is_object()) {
        return;
    }
    for (auto sit = klines.begin(); sit != klines.end(); ++sit) {
        const auto& dur_map = sit.value();
        if (!dur_map.is_object()) {
            continue;
        }
        for (auto dit = dur_map.begin(); dit != dur_map.end(); ++dit) {
            int64_t dur = 0;
            try {
                dur = std::stoll(dit.key());
            } catch (...) {
                continue;
            }
            merge_one_kline(sit.key(), dur, dit.value());
        }
    }
}

void DiffMergeEngine::merge_one_kline(std::string_view      sym,
                                      int64_t               dur,
                                      const nlohmann::json& bars) {
    if (!bars.is_array() || bars.empty()) {
        return;
    }

    auto& s = data_.klines.get_or_create(sym, dur, 200);

    auto parse_bar = [](const nlohmann::json& b) {
        KlineBar r;
        if (!b.is_object()) {
            return r;
        }
        auto num = [&]<typename T>(const char* k, T& dst) {
            if (auto v = b.find(k); v != b.end() && v->is_number()) {
                dst = v->get<T>();
            }
        };
        num("datetime", r.datetime);
        num("open", r.open);
        num("high", r.high);
        num("low", r.low);
        num("close", r.close);
        num("volume", r.volume);
        num("open_oi", r.open_oi);
        num("close_oi", r.close_oi);
        return r;
    };

    if (bars.size() > 1) {
        // TQ 的历史窗口可能分多帧投递，且分片顺序不保证（曾观察到先发近端、
        // 再补远端），不能把每个多根帧都当成“完整权威快照”整体替换，否则
        // 后到的远端分片会覆盖掉近端数据，形成中间空洞。统一按 datetime
        // 合并，既能补齐分片，也能与本地缓存/重连快照去重。
        for (auto& raw : bars) {
            KlineBar incoming = parse_bar(raw);
            auto     pos      = std::lower_bound(
                s.bars.begin(),
                s.bars.end(),
                incoming.datetime,
                [](const KlineBar& item, TimeStamp dt) { return item.datetime < dt; });
            if (pos != s.bars.end() && pos->datetime == incoming.datetime) {
                *pos = std::move(incoming);
            } else {
                s.bars.insert(pos, std::move(incoming));
            }
        }
        while (static_cast<int>(s.bars.size()) > s.capacity) {
            s.bars.pop_front();
        }
        s.changed_fields |= KlineChangeDetail::Reset;
        return;
    }

    // 单根：可能是最后一根更新、追加，或乱序到达的历史补丁。
    KlineBar b   = parse_bar(bars[0]);
    auto     pos = std::lower_bound(
        s.bars.begin(), s.bars.end(), b.datetime, [](const KlineBar& item, TimeStamp dt) {
            return item.datetime < dt;
        });
    if (pos != s.bars.end() && pos->datetime == b.datetime) {
        const bool was_last = (pos == std::prev(s.bars.end()));
        *pos                = std::move(b);
        s.changed_fields |= was_last ? KlineChangeDetail::LastUpdated : KlineChangeDetail::Reset;
    } else if (pos == s.bars.end()) {
        s.bars.push_back(std::move(b));
        while (static_cast<int>(s.bars.size()) > s.capacity) {
            s.bars.pop_front();
        }
        s.changed_fields |= KlineChangeDetail::Appended;
    } else {
        s.bars.insert(pos, std::move(b));
        while (static_cast<int>(s.bars.size()) > s.capacity) {
            s.bars.pop_front();
        }
        s.changed_fields |= KlineChangeDetail::Reset;
    }
}

} // namespace tqsdk
