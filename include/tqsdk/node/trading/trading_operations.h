#pragma once

#include "tqsdk/base/pch.h"

#include "tqsdk/base/gateway/trading_gateway.h"

namespace tqsdk {

/// 报单前的本地保证金/可开手数预估；不发送任何柜台命令。
struct PreInsertCheck {
    bool        ok            = false;
    std::string error;
    double      price         = 0.0;
    double      margin_per_lot = 0.0;
    double      margin        = 0.0;
    double      commission    = 0.0;
    double      available     = 0.0;
    std::uint64_t max_volume  = 0;
};

inline void to_json(nlohmann::json& j, const PreInsertCheck& c) {
    j = nlohmann::json{
        {"ok", c.ok},
        {"error", c.error},
        {"price", std::isfinite(c.price) ? nlohmann::json(c.price) : nlohmann::json(nullptr)},
        {"margin_per_lot", std::isfinite(c.margin_per_lot) ? nlohmann::json(c.margin_per_lot)
                                                           : nlohmann::json(nullptr)},
        {"margin", std::isfinite(c.margin) ? nlohmann::json(c.margin) : nlohmann::json(nullptr)},
        {"commission", std::isfinite(c.commission) ? nlohmann::json(c.commission)
                                                   : nlohmann::json(nullptr)},
        {"available", std::isfinite(c.available) ? nlohmann::json(c.available)
                                                 : nlohmann::json(nullptr)},
        {"max_volume", c.max_volume},
    };
}

/// 批量交易操作的结果。
struct BatchTradingResult {
    bool                 success = true;
    std::vector<OrderId> order_ids;
    std::vector<std::string> errors;
};

inline void to_json(nlohmann::json& j, const BatchTradingResult& r) {
    j = nlohmann::json{{"success", r.success},
                       {"order_ids", r.order_ids},
                       {"errors", r.errors}};
}

struct RollPositionRequest {
    std::string  from_symbol;
    std::string  to_symbol;
    std::uint64_t volume = 0; ///< 0 表示全部可移仓数量
};

struct ReversePositionRequest {
    std::string symbol;
};

inline void from_json(const nlohmann::json& j, RollPositionRequest& r) {
    r.from_symbol = j.value("from_symbol", std::string{});
    r.to_symbol   = j.value("to_symbol", std::string{});
    r.volume      = j.value("volume", std::uint64_t{0});
}

inline void from_json(const nlohmann::json& j, ReversePositionRequest& r) {
    r.symbol = j.value("symbol", std::string{});
}

} // namespace tqsdk
