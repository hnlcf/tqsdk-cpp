#include "tqsdk/gateway/ctp/ctp_account_service.h"

#include "tqsdk/gateway/ctp/ctp_td_gateway.h"

#include <ctime>

namespace tqsdk {

using ctp::set_field;

namespace {

double json_number(const nlohmann::json& value, double fallback = 0.0) {
    return value.is_number() ? value.get<double>() : fallback;
}

std::string json_string(const nlohmann::json& value, std::string fallback = {}) {
    return value.is_string() ? value.get<std::string>() : std::move(fallback);
}

char json_char(const nlohmann::json& value, char fallback) {
    const auto text = json_string(value);
    return text.empty() ? fallback : text.front();
}

std::string ctp_error(const CThostFtdcRspInfoField* info) {
    return info == nullptr ? std::string{} : ctp::cstr(info->ErrorMsg);
}

std::string current_trade_date() {
    std::time_t now = std::time(nullptr);
    std::tm     tm{};
#if defined(_WIN32)
    localtime_s(&tm, &now);
#else
    localtime_r(&now, &tm);
#endif
    char buf[16]{};
    std::strftime(buf, sizeof(buf), "%Y%m%d", &tm);
    return buf;
}

std::string current_trade_time() {
    std::time_t now = std::time(nullptr);
    std::tm     tm{};
#if defined(_WIN32)
    localtime_s(&tm, &now);
#else
    localtime_r(&now, &tm);
#endif
    char buf[16]{};
    std::strftime(buf, sizeof(buf), "%H%M%S", &tm);
    return buf;
}

} // namespace

void CtpTdGateway::complete_service(int            request_id,
                                    bool           ok,
                                    nlohmann::json result,
                                    std::string    error) {
    auto it = service_waiters_.find(request_id);
    if (it == service_waiters_.end() || !it->second || it->second->done) {
        return;
    }
    auto& waiter  = *it->second;
    waiter.done   = true;
    waiter.ok     = ok;
    waiter.result = std::move(result);
    waiter.error  = std::move(error);
    if (waiter.timer) {
        waiter.timer->cancel();
    }
}

void CtpTdGateway::fail_pending_services(std::string_view reason) {
    for (auto& [id, waiter] : service_waiters_) {
        if (waiter && !waiter->done) {
            complete_service(id, false, nlohmann::json::object(), std::string(reason));
        }
    }
}

void CtpTdGateway::register_services(ipc::GatewayServiceRegistry& registry) {
    registry.add(std::make_unique<CtpAccountService>(this));
}

asio::awaitable<TradingServiceResult>
CtpTdGateway::request_service(std::string               service,
                              std::string               method,
                              nlohmann::json            params,
                              std::chrono::milliseconds timeout) {
    if (service != "ctp_account") {
        co_return TradingServiceResult{false, nlohmann::json::object(), "unsupported CTP service"};
    }
    co_await asio::dispatch(ex_, asio::use_awaitable);
    if (api_ == nullptr || !logged_in_.load(std::memory_order_acquire)) {
        co_return TradingServiceResult{false, nlohmann::json::object(), "CTP not logged in"};
    }

    auto waiter                  = std::make_shared<ServiceWaiter>();
    waiter->timer                = std::make_shared<boost::asio::steady_timer>(ex_);
    const int request_id         = ++next_service_request_id_;
    service_waiters_[request_id] = waiter;
    service_methods_[request_id] = method;
    if (method == "settlement.query") {
        service_accum_[request_id] = nlohmann::json{{"content", ""}};
    } else if (method == "settlement.confirm_status") {
        // CTP 在“未确认”时可能只回一个 pSettlementInfoConfirm=nullptr 的
        // bIsLast=true；必须返回合法对象，不能让 node 序列化出 null。
        service_accum_[request_id] = nlohmann::json::object();
    } else if (method == "transfer.banks") {
        service_accum_[request_id] = nlohmann::json{{"banks", nlohmann::json::array()}};
    } else if (method == "transfer.registration") {
        service_accum_[request_id] = nlohmann::json{{"accounts", nlohmann::json::array()}};
    } else if (method == "transfer.serial") {
        service_accum_[request_id] = nlohmann::json{{"transactions", nlohmann::json::array()}};
    }

    int ret = 0;
    if (method == "settlement.query") {
        CThostFtdcQrySettlementInfoField req{};
        set_field(req.BrokerID, sizeof(req.BrokerID), cfg_.broker_id);
        set_field(req.InvestorID, sizeof(req.InvestorID), cfg_.user_id);
        set_field(req.AccountID, sizeof(req.AccountID), cfg_.user_id);
        set_field(req.CurrencyID, sizeof(req.CurrencyID), "CNY");
        set_field(req.TradingDay,
                  sizeof(req.TradingDay),
                  json_string(params.value("trading_day", nlohmann::json{})));
        ret = api_->ReqQrySettlementInfo(&req, request_id);
    } else if (method == "settlement.confirm_status") {
        CThostFtdcQrySettlementInfoConfirmField req{};
        set_field(req.BrokerID, sizeof(req.BrokerID), cfg_.broker_id);
        set_field(req.InvestorID, sizeof(req.InvestorID), cfg_.user_id);
        set_field(req.AccountID, sizeof(req.AccountID), cfg_.user_id);
        set_field(req.CurrencyID, sizeof(req.CurrencyID), "CNY");
        ret = api_->ReqQrySettlementInfoConfirm(&req, request_id);
    } else if (method == "settlement.confirm") {
        CThostFtdcSettlementInfoConfirmField req{};
        set_field(req.BrokerID, sizeof(req.BrokerID), cfg_.broker_id);
        set_field(req.InvestorID, sizeof(req.InvestorID), cfg_.user_id);
        set_field(req.AccountID, sizeof(req.AccountID), cfg_.user_id);
        set_field(req.CurrencyID, sizeof(req.CurrencyID), "CNY");
        set_field(req.ConfirmDate, sizeof(req.ConfirmDate), current_trade_date());
        set_field(req.ConfirmTime, sizeof(req.ConfirmTime), current_trade_time());
        ret = api_->ReqSettlementInfoConfirm(&req, request_id);
    } else if (method == "transfer.banks") {
        CThostFtdcQryTransferBankField req{};
        set_field(
            req.BankID, sizeof(req.BankID), json_string(params.value("bank_id", nlohmann::json{})));
        set_field(req.BankBrchID,
                  sizeof(req.BankBrchID),
                  json_string(params.value("bank_branch_id", nlohmann::json{})));
        ret = api_->ReqQryTransferBank(&req, request_id);
    } else if (method == "transfer.registration") {
        CThostFtdcQryAccountregisterField req{};
        set_field(req.BrokerID, sizeof(req.BrokerID), cfg_.broker_id);
        set_field(req.AccountID, sizeof(req.AccountID), cfg_.user_id);
        set_field(
            req.BankID, sizeof(req.BankID), json_string(params.value("bank_id", nlohmann::json{})));
        set_field(req.BankBranchID,
                  sizeof(req.BankBranchID),
                  json_string(params.value("bank_branch_id", nlohmann::json{})));
        set_field(req.CurrencyID, sizeof(req.CurrencyID), "CNY");
        ret = api_->ReqQryAccountregister(&req, request_id);
    } else if (method == "transfer.serial") {
        CThostFtdcQryTransferSerialField req{};
        set_field(req.BrokerID, sizeof(req.BrokerID), cfg_.broker_id);
        set_field(req.AccountID, sizeof(req.AccountID), cfg_.user_id);
        set_field(
            req.BankID, sizeof(req.BankID), json_string(params.value("bank_id", nlohmann::json{})));
        set_field(req.CurrencyID, sizeof(req.CurrencyID), "CNY");
        ret = api_->ReqQryTransferSerial(&req, request_id);
    } else if (method == "transfer.bank_balance") {
        CThostFtdcReqQueryAccountField req{};
        set_field(req.TradeCode, sizeof(req.TradeCode), "204002");
        set_field(
            req.BankID, sizeof(req.BankID), json_string(params.value("bank_id", nlohmann::json{})));
        set_field(req.BankBranchID,
                  sizeof(req.BankBranchID),
                  json_string(params.value("bank_branch_id", nlohmann::json{})));
        set_field(req.BrokerID, sizeof(req.BrokerID), cfg_.broker_id);
        set_field(req.AccountID, sizeof(req.AccountID), cfg_.user_id);
        set_field(req.BankAccount,
                  sizeof(req.BankAccount),
                  json_string(params.value("bank_account", nlohmann::json{})));
        set_field(req.BankPassWord,
                  sizeof(req.BankPassWord),
                  json_string(params.value("bank_password", nlohmann::json{})));
        set_field(req.Password, sizeof(req.Password), cfg_.password);
        set_field(req.CurrencyID, sizeof(req.CurrencyID), "CNY");
        req.BankAccType = THOST_FTDC_BAT_SavingCard;
        req.CustType    = THOST_FTDC_CUSTT_Person;
        req.RequestID   = request_id;
        req.IdCardType  = json_char(params.value("id_card_type", nlohmann::json{"1"}), '1');
        set_field(req.IdentifiedCardNo,
                  sizeof(req.IdentifiedCardNo),
                  json_string(params.value("id_card_no", nlohmann::json{})));
        set_field(req.CustomerName,
                  sizeof(req.CustomerName),
                  json_string(params.value("customer_name", nlohmann::json{})));
        ret = api_->ReqQueryBankAccountMoneyByFuture(&req, request_id);
    } else if (method == "transfer.submit") {
        const auto direction = json_string(params.value("direction", nlohmann::json{}));
        if (direction != "bank_to_future" && direction != "future_to_bank") {
            ret = -1;
            complete_service(request_id,
                             false,
                             nlohmann::json::object(),
                             "direction must be bank_to_future or future_to_bank");
        } else if (json_number(params.value("amount", nlohmann::json{})) <= 0) {
            ret = -1;
            complete_service(
                request_id, false, nlohmann::json::object(), "amount must be positive");
        } else {
            CThostFtdcReqTransferField req{};
            const bool                 bank_to_future = direction == "bank_to_future";
            set_field(req.TradeCode, sizeof(req.TradeCode), bank_to_future ? "202001" : "202002");
            set_field(req.BankID,
                      sizeof(req.BankID),
                      json_string(params.value("bank_id", nlohmann::json{})));
            set_field(req.BankBranchID,
                      sizeof(req.BankBranchID),
                      json_string(params.value("bank_branch_id", nlohmann::json{})));
            set_field(req.BrokerID, sizeof(req.BrokerID), cfg_.broker_id);
            set_field(req.BrokerBranchID, sizeof(req.BrokerBranchID), "0000");
            set_field(req.TradeDate, sizeof(req.TradeDate), current_trade_date());
            set_field(req.TradeTime, sizeof(req.TradeTime), current_trade_time());
            set_field(req.AccountID, sizeof(req.AccountID), cfg_.user_id);
            set_field(req.BankAccount,
                      sizeof(req.BankAccount),
                      json_string(params.value("bank_account", nlohmann::json{})));
            set_field(req.BankPassWord,
                      sizeof(req.BankPassWord),
                      json_string(params.value("bank_password", nlohmann::json{})));
            set_field(req.Password, sizeof(req.Password), cfg_.password);
            set_field(req.CurrencyID, sizeof(req.CurrencyID), "CNY");
            set_field(req.CustomerName,
                      sizeof(req.CustomerName),
                      json_string(params.value("customer_name", nlohmann::json{})));
            req.IdCardType = json_char(params.value("id_card_type", nlohmann::json{"1"}), '1');
            set_field(req.IdentifiedCardNo,
                      sizeof(req.IdentifiedCardNo),
                      json_string(params.value("id_card_no", nlohmann::json{})));
            req.BankAccType       = THOST_FTDC_BAT_SavingCard;
            req.CustType          = THOST_FTDC_CUSTT_Person;
            req.InstallID         = 1;
            req.FutureSerial      = ++transfer_serial_;
            req.RequestID         = request_id;
            req.TradeAmount       = json_number(params.value("amount", nlohmann::json{}));
            req.FutureFetchAmount = req.TradeAmount;
            req.FeePayFlag        = '0';
            req.VerifyCertNoFlag  = '0';
            req.BankPwdFlag       = '0';
            req.SecuPwdFlag       = '0';
            req.LastFragment      = THOST_FTDC_LF_Yes;
            ret = bank_to_future ? api_->ReqFromBankToFutureByFuture(&req, request_id)
                                 : api_->ReqFromFutureToBankByFuture(&req, request_id);
        }
    } else {
        ret = -1;
        complete_service(request_id,
                         false,
                         nlohmann::json::object(),
                         fmt::format("unknown CTP account method '{}'", method));
    }

    if (ret != 0) {
        complete_service(request_id,
                         false,
                         nlohmann::json::object(),
                         fmt::format("CTP request '{}' rejected: ret={}", method, ret));
    }
    if (!waiter->done) {
        waiter->timer->expires_after(timeout);
        boost::system::error_code ec;
        co_await waiter->timer->async_wait(asio::redirect_error(asio::use_awaitable, ec));
    }

    TradingServiceResult result;
    result.ok     = waiter->done && waiter->ok;
    result.result = waiter->result;
    result.error  = waiter->error;
    if (!waiter->done) {
        result.ok    = false;
        result.error = "CTP service request timeout";
    }
    service_waiters_.erase(request_id);
    service_accum_.erase(request_id);
    service_methods_.erase(request_id);
    co_return result;
}

void CtpTdGateway::handle_qry_settlement(const CThostFtdcSettlementInfoField* row,
                                         const CThostFtdcRspInfoField*        info,
                                         int                                  request_id,
                                         bool                                 is_last) {
    if (!service_waiters_.contains(request_id)) {
        return;
    }
    auto& result = service_accum_[request_id];
    if (!result.is_object()) {
        result = nlohmann::json{{"content", ""}};
    }
    if (row != nullptr) {
        result["trading_day"]   = row->TradingDay;
        result["settlement_id"] = row->SettlementID;
        result["broker_id"]     = row->BrokerID;
        result["account_id"]    = row->AccountID;
        result["currency"]      = row->CurrencyID;
        // CTP 结算单正文按多条回调分片返回，且通常为 GB18030。先按原始字节
        // 拼接，最后整体转 UTF-8，避免多字节字符恰好被分片截断。
        const auto* end     = std::find(row->Content, row->Content + sizeof(row->Content), '\0');
        std::string content = result.value("content", std::string{});
        content.append(row->Content, static_cast<std::size_t>(end - row->Content));
        result["content"] = std::move(content);
    }
    if (!is_last) {
        return;
    }
    if (info != nullptr && info->ErrorID != 0) {
        complete_service(request_id, false, nlohmann::json::object(), ctp_error(info));
        return;
    }
    result["content"] = ctp::to_utf8(result.value("content", std::string{}));
    complete_service(request_id, true, result, {});
}

void CtpTdGateway::handle_qry_settlement_confirm(const CThostFtdcSettlementInfoConfirmField* row,
                                                 const CThostFtdcRspInfoField*               info,
                                                 int  request_id,
                                                 bool is_last) {
    if (!service_waiters_.contains(request_id)) {
        return;
    }
    if (row != nullptr) {
        service_accum_[request_id] = nlohmann::json{{"broker_id", row->BrokerID},
                                                    {"investor_id", row->InvestorID},
                                                    {"confirm_date", row->ConfirmDate},
                                                    {"confirm_time", row->ConfirmTime},
                                                    {"settlement_id", row->SettlementID},
                                                    {"account_id", row->AccountID},
                                                    {"currency", row->CurrencyID}};
    }
    if (!is_last) {
        return;
    }
    if (info != nullptr && info->ErrorID != 0) {
        complete_service(request_id, false, nlohmann::json::object(), ctp_error(info));
        return;
    }
    complete_service(request_id, true, service_accum_[request_id], {});
}

void CtpTdGateway::handle_qry_transfer_bank(const CThostFtdcTransferBankField* row,
                                            const CThostFtdcRspInfoField*      info,
                                            int                                request_id,
                                            bool                               is_last) {
    if (!service_waiters_.contains(request_id)) {
        return;
    }
    auto& result = service_accum_[request_id];
    if (!result.is_object()) {
        result = nlohmann::json{{"banks", nlohmann::json::array()}};
    }
    if (row != nullptr) {
        result["banks"].push_back(nlohmann::json{{"bank_id", row->BankID},
                                                 {"bank_branch_id", row->BankBrchID},
                                                 {"bank_name", ctp::cstr(row->BankName)},
                                                 {"active", row->IsActive == '1'}});
    }
    if (!is_last) {
        return;
    }
    if (info != nullptr && info->ErrorID != 0) {
        complete_service(request_id, false, nlohmann::json::object(), ctp_error(info));
        return;
    }
    complete_service(request_id, true, result, {});
}

void CtpTdGateway::handle_qry_transfer_serial(const CThostFtdcTransferSerialField* row,
                                              const CThostFtdcRspInfoField*        info,
                                              int                                  request_id,
                                              bool                                 is_last) {
    if (!service_waiters_.contains(request_id)) {
        return;
    }
    auto& result = service_accum_[request_id];
    if (!result.is_object()) {
        result = nlohmann::json{{"transactions", nlohmann::json::array()}};
    }
    if (row != nullptr) {
        result["transactions"].push_back(nlohmann::json{{"plate_serial", row->PlateSerial},
                                                        {"trade_date", row->TradeDate},
                                                        {"trading_day", row->TradingDay},
                                                        {"trade_time", row->TradeTime},
                                                        {"trade_code", row->TradeCode},
                                                        {"bank_id", row->BankID},
                                                        {"bank_branch_id", row->BankBranchID},
                                                        {"bank_account", row->BankAccount},
                                                        {"account_id", row->AccountID},
                                                        {"currency", row->CurrencyID},
                                                        {"amount", row->TradeAmount},
                                                        {"error_id", row->ErrorID},
                                                        {"error_msg", ctp::cstr(row->ErrorMsg)}});
    }
    if (!is_last) {
        return;
    }
    if (info != nullptr && info->ErrorID != 0) {
        complete_service(request_id, false, nlohmann::json::object(), ctp_error(info));
        return;
    }
    complete_service(request_id, true, result, {});
}

void CtpTdGateway::handle_qry_account_register(const CThostFtdcAccountregisterField* row,
                                               const CThostFtdcRspInfoField*         info,
                                               int                                   request_id,
                                               bool                                  is_last) {
    if (!service_waiters_.contains(request_id)) {
        return;
    }
    auto& result = service_accum_[request_id];
    if (!result.is_object()) {
        result = nlohmann::json{{"accounts", nlohmann::json::array()}};
    }
    if (row != nullptr) {
        result["accounts"].push_back(nlohmann::json{{"trade_day", row->TradeDay},
                                                    {"bank_id", row->BankID},
                                                    {"bank_branch_id", row->BankBranchID},
                                                    {"bank_account", row->BankAccount},
                                                    {"broker_id", row->BrokerID},
                                                    {"broker_branch_id", row->BrokerBranchID},
                                                    {"account_id", row->AccountID},
                                                    {"currency", row->CurrencyID},
                                                    {"customer_name", ctp::cstr(row->CustomerName)},
                                                    {"id_card_type", row->IdCardType},
                                                    {"id_card_no", row->IdentifiedCardNo},
                                                    {"bank_account_type", row->BankAccType},
                                                    {"cust_type", row->CustType}});
    }
    if (!is_last) {
        return;
    }
    if (info != nullptr && info->ErrorID != 0) {
        complete_service(request_id, false, nlohmann::json::object(), ctp_error(info));
        return;
    }
    complete_service(request_id, true, result, {});
}

void CtpTdGateway::handle_rtn_bank_balance(const CThostFtdcNotifyQueryAccountField* row) {
    if (row == nullptr) {
        return;
    }
    int request_id = row->RequestID;
    if (!service_waiters_.contains(request_id)) {
        for (const auto& [id, method] : service_methods_) {
            if (method == "transfer.bank_balance") {
                request_id = id;
                break;
            }
        }
    }
    if (!service_waiters_.contains(request_id)) {
        return;
    }
    if (row->ErrorID != 0) {
        complete_service(request_id, false, nlohmann::json::object(), ctp::cstr(row->ErrorMsg));
        return;
    }
    complete_service(request_id,
                     true,
                     nlohmann::json{{"bank_account", row->BankAccount},
                                    {"account_id", row->AccountID},
                                    {"currency", row->CurrencyID},
                                    {"bank_available", row->BankUseAmount},
                                    {"bank_fetch", row->BankFetchAmount}},
                     {});
}

void CtpTdGateway::handle_transfer_result(const CThostFtdcReqTransferField* row,
                                          const CThostFtdcRspInfoField*     info,
                                          int                               request_id,
                                          bool                              is_last,
                                          bool                              bank_to_future) {
    if (!service_waiters_.contains(request_id) || !is_last) {
        return;
    }
    if (info != nullptr && info->ErrorID != 0) {
        complete_service(request_id, false, nlohmann::json::object(), ctp_error(info));
        return;
    }
    nlohmann::json result = nlohmann::json{
        {"success", true}, {"direction", bank_to_future ? "bank_to_future" : "future_to_bank"}};
    if (row != nullptr) {
        result["trade_code"]   = row->TradeCode;
        result["bank_id"]      = row->BankID;
        result["bank_account"] = row->BankAccount;
        result["account_id"]   = row->AccountID;
        result["amount"]       = row->TradeAmount;
        result["currency"]     = row->CurrencyID;
        result["plate_serial"] = row->PlateSerial;
        result["trade_date"]   = row->TradeDate;
        result["trade_time"]   = row->TradeTime;
        result["request_id"]   = row->RequestID;
    }
    complete_service(request_id, true, result, {});
}

void CtpTdGateway::handle_transfer_error(const CThostFtdcReqTransferField* row,
                                         const CThostFtdcRspInfoField*     info,
                                         bool                              bank_to_future) {
    if (info == nullptr) {
        return;
    }
    int request_id = row != nullptr ? row->RequestID : 0;
    if (!service_waiters_.contains(request_id)) {
        for (const auto& [id, method] : service_methods_) {
            if (method == "transfer.submit") {
                request_id = id;
                break;
            }
        }
    }
    if (service_waiters_.contains(request_id)) {
        complete_service(request_id, false, nlohmann::json::object(), ctp_error(info));
    }
}

asio::awaitable<ipc::ServiceResponse>
CtpAccountService::handle(const ipc::ServiceRequest& request) {
    ipc::ServiceResponse response;
    response.rid = request.rid;
    auto result  = co_await td_->request_service(
        "ctp_account", request.method, request.params, std::chrono::seconds(20));
    response.ok     = result.ok;
    response.result = std::move(result.result);
    response.error  = std::move(result.error);
    co_return response;
}

} // namespace tqsdk
