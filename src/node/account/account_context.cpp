#include "tqsdk/node/account/account_context.h"

namespace tqsdk {

namespace {

nlohmann::json num(double value) {
    return std::isfinite(value) ? nlohmann::json(value) : nlohmann::json(nullptr);
}

} // namespace

nlohmann::json AccountContext::account_snapshot() const {
    const auto& a = api_->get_account();
    return nlohmann::json{{"account_id", id_},
                          {"balance", num(a.balance)},
                          {"available", num(a.available)},
                          {"margin", num(a.margin)},
                          {"float_profit", num(a.float_profit)},
                          {"close_profit", num(a.close_profit)},
                          {"commission", num(a.commission)},
                          {"risk_ratio", num(a.risk_ratio)}};
}

nlohmann::json AccountContext::positions_snapshot() const {
    auto out = nlohmann::json::array();
    for (const auto& [symbol, p] : data().positions) {
        out.push_back(nlohmann::json{{"account_id", id_},
                                     {"instrument_id", symbol},
                                     {"volume_long", p.volume_long},
                                     {"volume_short", p.volume_short},
                                     {"open_price_long", num(p.open_price_long)},
                                     {"open_price_short", num(p.open_price_short)},
                                     {"float_profit", num(p.float_profit)},
                                     {"last_price", num(p.last_price)},
                                     {"margin", num(p.margin)}});
    }
    return out;
}

nlohmann::json AccountContext::portfolio_snapshot() const {
    return nlohmann::json{{"account", account_snapshot()},
                          {"positions", positions_snapshot()}};
}

} // namespace tqsdk
