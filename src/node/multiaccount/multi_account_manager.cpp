#include "tqsdk/node/multiaccount/multi_account_manager.h"

namespace tqsdk {

bool MultiAccountManager::add_account(AccountId               account_id,
                                      std::shared_ptr<TqApi> api,
                                      std::string             label) {
    if (!api) {
        return false;
    }
    auto context =
        std::make_shared<AccountContext>(account_id, std::move(api), std::move(label));
    return add_account(std::move(account_id), std::move(context));
}

bool MultiAccountManager::add_account(AccountId                       account_id,
                                      std::shared_ptr<AccountContext> context) {
    if (account_id.empty() || !context || !context->valid()) {
        return false;
    }
    std::lock_guard lock(mutex_);
    const bool      inserted = accounts_.try_emplace(account_id, std::move(context)).second;
    if (inserted && default_account_id_.empty()) {
        default_account_id_ = account_id;
    }
    return inserted;
}

bool MultiAccountManager::remove_account(const AccountId& account_id) {
    std::shared_ptr<AccountContext> retiring;
    AccountRemovedHandler           handler;
    {
        std::lock_guard lock(mutex_);
        auto            it = accounts_.find(account_id);
        if (it == accounts_.end() || account_id == default_account_id_) {
            return false;
        }
        handler  = account_removed_handler_;
        retiring = std::move(it->second);
        accounts_.erase(it);
        // Retain until io_context drain; see close().
        retired_contexts_.push_back(retiring);
    }
    // Stop downstream clients before the API disappears.
    if (handler) {
        try {
            handler(account_id);
        } catch (...) {
        }
    }
    if (retiring && retiring->api_ptr()) {
        retiring->api_ptr()->close();
    }
    return true;
}

bool MultiAccountManager::set_account_label(const AccountId& account_id, std::string label) {
    std::lock_guard lock(mutex_);
    auto            it = accounts_.find(account_id);
    if (it == accounts_.end()) {
        return false;
    }
    it->second->set_label(std::move(label));
    return true;
}

bool MultiAccountManager::is_primary_account(const AccountId& account_id) const {
    std::lock_guard lock(mutex_);
    return !default_account_id_.empty() && account_id == default_account_id_;
}

std::string MultiAccountManager::primary_account_id() const {
    std::lock_guard lock(mutex_);
    return default_account_id_;
}

void MultiAccountManager::set_account_removed_handler(AccountRemovedHandler handler) {
    std::lock_guard lock(mutex_);
    account_removed_handler_ = std::move(handler);
}

std::shared_ptr<TqApi> MultiAccountManager::find_account(const AccountId& account_id) const {
    auto context = find_context(account_id);
    return context ? context->api_ptr() : nullptr;
}

std::shared_ptr<AccountContext>
MultiAccountManager::find_context(const AccountId& account_id) const {
    std::lock_guard lock(mutex_);
    auto            it = accounts_.find(account_id);
    return it == accounts_.end() ? nullptr : it->second;
}

std::string MultiAccountManager::default_account_id() const {
    std::lock_guard lock(mutex_);
    return default_account_id_;
}

std::vector<MultiAccountManager::AccountId> MultiAccountManager::account_ids() const {
    std::lock_guard        lock(mutex_);
    std::vector<AccountId> out;
    out.reserve(accounts_.size());
    for (const auto& [id, _] : accounts_) {
        out.push_back(id);
    }
    std::sort(out.begin(), out.end());
    return out;
}

asio::awaitable<Order*> MultiAccountManager::insert_order(const AccountId&      account_id,
                                                          const InsertOrderReq& req) {
    auto api = find_account(account_id);
    if (!api) {
        co_return nullptr;
    }
    co_return co_await api->insert_order(req);
}

asio::awaitable<CommandAck> MultiAccountManager::cancel_order(const AccountId&      account_id,
                                                              const CancelOrderReq& req) {
    auto api = find_account(account_id);
    if (!api) {
        co_return CommandAck{false, req.order_id, "account not found"};
    }
    co_return co_await api->cancel_order(req);
}

void MultiAccountManager::close() {
    std::vector<std::pair<AccountId, std::shared_ptr<AccountContext>>> closing;
    AccountRemovedHandler                                              handler;
    {
        std::lock_guard lock(mutex_);
        closing.reserve(accounts_.size());
        handler = account_removed_handler_;
        for (auto& [id, api] : accounts_) {
            closing.emplace_back(id, std::move(api));
        }
        accounts_.clear();
        default_account_id_.clear();
        for (const auto& [id, context] : closing) {
            retired_contexts_.push_back(context);
        }
    }
    for (const auto& [id, context] : closing) {
        if (handler) {
            try {
                handler(id);
            } catch (...) {
            }
        }
        if (context && context->api_ptr()) {
            context->api_ptr()->close();
        }
    }
}

namespace {

nlohmann::json account_json(const TqApi& api) {
    const auto& a   = api.get_account();
    auto        num = [](double v) {
        return std::isfinite(v) ? nlohmann::json(v) : nlohmann::json(nullptr);
    };
    return nlohmann::json{
        {"account_id", a.account_id},
        {"balance", num(a.balance)},
        {"available", num(a.available)},
        {"margin", num(a.margin)},
        {"float_profit", num(a.float_profit)},
        {"close_profit", num(a.close_profit)},
        {"commission", num(a.commission)},
        {"risk_ratio", num(a.risk_ratio)},
    };
}

nlohmann::json positions_json(const TqApi& api) {
    auto out = nlohmann::json::array();
    for (const auto& [symbol, p] : api.data().positions) {
        out.push_back(nlohmann::json{{"instrument_id", symbol},
                                     {"volume_long", p.volume_long},
                                     {"volume_short", p.volume_short},
                                     {"open_price_long", p.open_price_long},
                                     {"open_price_short", p.open_price_short},
                                     {"float_profit", p.float_profit},
                                     {"last_price", p.last_price}});
    }
    return out;
}

nlohmann::json orders_json(const TqApi& api) {
    auto out = nlohmann::json::array();
    for (const auto& [id, o] : api.data().orders) {
        out.push_back(nlohmann::json{{"order_id", id},
                                     {"instrument_id", o.instrument_id},
                                     {"direction", magic_enum::enum_name(o.direction)},
                                     {"offset", magic_enum::enum_name(o.offset)},
                                     {"volume_orign", o.volume_orign},
                                     {"volume_left", o.volume_left},
                                     {"status", magic_enum::enum_name(o.status)},
                                     {"is_dead", o.is_dead},
                                     {"is_error", o.is_error},
                                     {"last_msg", o.last_msg}});
    }
    return out;
}

nlohmann::json trades_json(const TqApi& api) {
    auto out = nlohmann::json::array();
    for (const auto& [id, t] : api.data().trades) {
        out.push_back(nlohmann::json{{"trade_id", id},
                                     {"order_id", t.order_id},
                                     {"instrument_id", t.instrument_id},
                                     {"direction", magic_enum::enum_name(t.direction)},
                                     {"offset", magic_enum::enum_name(t.offset)},
                                     {"price", t.price},
                                     {"volume", t.volume}});
    }
    return out;
}

} // namespace

nlohmann::json MultiAccountManager::snapshot() const {
    std::vector<std::pair<AccountId, std::shared_ptr<AccountContext>>> copy;
    std::string                                                       primary;
    {
        std::lock_guard lock(mutex_);
        primary = default_account_id_;
        copy.reserve(accounts_.size());
        for (const auto& [id, context] : accounts_) {
            copy.emplace_back(id, context);
        }
    }
    std::sort(
        copy.begin(), copy.end(), [](const auto& a, const auto& b) { return a.first < b.first; });

    auto out = nlohmann::json::object();
    for (const auto& [id, context] : copy) {
        const auto& api = *context->api();
        out[id]         = nlohmann::json{{"account", account_json(api)},
                                         {"label", context->label()},
                                         {"primary", id == primary},
                                         {"ready", context->ready()},
                                         {"positions", positions_json(api)},
                                         {"orders", orders_json(api)},
                                         {"trades", trades_json(api)}};
    }
    return out;
}

nlohmann::json MultiAccountManager::portfolio() const {
    const auto snapshot_json = snapshot();
    auto       accounts      = nlohmann::json::object();
    auto       positions     = nlohmann::json::array();
    double     balance = 0.0, available = 0.0, margin = 0.0, float_profit = 0.0, close_profit = 0.0,
               commission = 0.0;

    auto add = [](double& total, const nlohmann::json& value) {
        if (value.is_number()) {
            total += value.get<double>();
        }
    };

    for (const auto& [account_id, value] : snapshot_json.items()) {
        accounts[account_id] = value;
        if (!value.contains("account")) {
            continue;
        }
        const auto& account = value["account"];
        add(balance, account.value("balance", nlohmann::json(nullptr)));
        add(available, account.value("available", nlohmann::json(nullptr)));
        add(margin, account.value("margin", nlohmann::json(nullptr)));
        add(float_profit, account.value("float_profit", nlohmann::json(nullptr)));
        add(close_profit, account.value("close_profit", nlohmann::json(nullptr)));
        add(commission, account.value("commission", nlohmann::json(nullptr)));
        if (value.contains("positions")) {
            for (const auto& position : value["positions"]) {
                auto row          = position;
                row["account_id"] = account_id;
                positions.push_back(std::move(row));
            }
        }
    }

    return nlohmann::json{
        {"accounts", std::move(accounts)},
        {"positions", std::move(positions)},
        {"totals",
         nlohmann::json{{"balance", balance},
                        {"available", available},
                        {"margin", margin},
                        {"float_profit", float_profit},
                        {"close_profit", close_profit},
                        {"commission", commission}}},
    };
}

} // namespace tqsdk
