#pragma once

#include "tqsdk/base/pch.h"

#include "tqsdk/ipc/gateway_service.h"

namespace tqsdk {

class CtpTdGateway;

/// CTP 柜台低频服务：结算单查询/确认、银期转账查询/提交/流水。
/// 实际 CTP 调用与回调关联在 CtpTdGateway 上（必须在其 core strand 执行）。
class CtpAccountService final : public ipc::IGatewayService {
public:
    explicit CtpAccountService(CtpTdGateway* td)
        : td_(td) {}

    std::string_view name() const noexcept override { return "ctp_account"; }

    asio::awaitable<ipc::ServiceResponse> handle(const ipc::ServiceRequest& request) override;

private:
    CtpTdGateway* td_ = nullptr;
};

} // namespace tqsdk
