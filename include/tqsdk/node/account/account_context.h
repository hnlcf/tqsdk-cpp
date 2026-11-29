#pragma once

#include "tqsdk/base/pch.h"

#include "tqsdk/node/api/tqapi.h"

namespace tqsdk {

/// 一个交易账户的运行时上下文。
///
/// 账户隔离的边界放在这里：账户 id、TqApi、DataManager 和生命周期一起管理。
/// 多账户管理器、REST 路由和账户级 WS hub 都以 AccountContext 为单位，
/// 而不是在调用链上散传 `account_id + TqApi*`。
class AccountContext {
public:
    using AccountId = std::string;

    AccountContext(AccountId id, std::shared_ptr<TqApi> api, std::string label = {})
        : id_(std::move(id)),
          api_(std::move(api)),
          label_(std::move(label)) {}

    AccountContext(const AccountContext&)            = delete;
    AccountContext& operator=(const AccountContext&) = delete;

    const AccountId&       id() const noexcept { return id_; }
    const std::string&     label() const noexcept { return label_; }
    void                   set_label(std::string label) { label_ = std::move(label); }
    bool                   valid() const noexcept { return api_ != nullptr; }
    TqApi*                 api() noexcept { return api_.get(); }
    const TqApi*           api() const noexcept { return api_.get(); }
    std::shared_ptr<TqApi> api_ptr() const noexcept { return api_; }
    DataManager&           data() noexcept { return api_->data(); }
    const DataManager&     data() const noexcept { return api_->data(); }
    bool                   ready() const noexcept { return api_ && api_->ready(); }

    nlohmann::json account_snapshot() const;
    nlohmann::json positions_snapshot() const;
    nlohmann::json portfolio_snapshot() const;

private:
    AccountId              id_;
    std::shared_ptr<TqApi> api_;
    std::string            label_;
};

} // namespace tqsdk
