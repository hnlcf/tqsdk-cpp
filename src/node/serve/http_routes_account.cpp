#include "tqsdk/node/serve/http_server.h"

#include "http_route_handlers.h"

namespace tqsdk {
namespace serve {

namespace {

bool loopback_address(std::string_view address) {
    return address == "127.0.0.1" || address == "localhost" || address == "::1" ||
           address == "[::1]";
}

/// 对端字符串由 peer_string() 生成，格式为 "ip:port"（IPv6 为 "::1:port"）。
bool loopback_peer(std::string_view peer) {
    if (peer.empty()) {
        return false;
    }
    std::string host(peer);
    if (host.front() == '[') {
        const auto end = host.find(']');
        if (end == std::string::npos) {
            return false;
        }
        host = host.substr(1, end - 1);
    } else {
        const auto colon = host.rfind(':');
        if (colon != std::string::npos) {
            host.resize(colon);
        }
    }
    return loopback_address(host) || host.starts_with("127.") || host.starts_with("::ffff:127.");
}

double env_limit(const char* name) {
    const char* value = std::getenv(name);
    if (value == nullptr || *value == '\0') {
        return 0.0;
    }
    char* end           = nullptr;
    errno               = 0;
    const double parsed = std::strtod(value, &end);
    return errno == 0 && end != value && parsed > 0 ? parsed : 0.0;
}

std::string utc_day() {
    const auto        now   = std::chrono::system_clock::now();
    const std::time_t value = std::chrono::system_clock::to_time_t(now);
    std::tm           tm{};
#if defined(_WIN32)
    gmtime_s(&tm, &value);
#else
    gmtime_r(&value, &tm);
#endif
    char buf[16]{};
    std::strftime(buf, sizeof(buf), "%Y%m%d", &tm);
    return buf;
}

} // namespace

bool HttpServer::RouteHandlers::account_api_allowed(std::string_view peer) const noexcept {
    return owner.auth_.enabled || loopback_address(owner.bind_address_) || loopback_peer(peer);
}

asio::awaitable<ServeResult<json>>
HttpServer::RouteHandlers::ctp_service(std::string account, std::string method, json params) {
    auto scope_result = account_scope(account);
    if (!scope_result) {
        co_return std::unexpected(scope_result.error());
    }
    auto result = co_await scope_result->api->request_trading_service(
        "ctp_account", std::move(method), std::move(params), std::chrono::seconds(25));
    if (!result.ok) {
        co_return make_serve_error(
            http::status::bad_gateway,
            json{{"error", result.error.empty() ? "CTP account service failed" : result.error}},
            ServeErrorCode::service_unavailable);
    }
    co_return result.result;
}

asio::awaitable<ServeResult<json>>
HttpServer::RouteHandlers::settlement(Query<SettlementQuery> query, PeerAddress peer) {
    if (!account_api_allowed(peer.value)) {
        co_return make_serve_error(http::status::forbidden,
                                   json{{"error", "settlement API requires node auth or loopback"}},
                                   ServeErrorCode::service_unavailable);
    }
    co_return co_await ctp_service(
        query.value.account, "settlement.query", json{{"trading_day", query.value.trading_day}});
}

asio::awaitable<ServeResult<json>>
HttpServer::RouteHandlers::settlement_confirm_status(Query<SettlementQuery> query,
                                                     PeerAddress            peer) {
    if (!account_api_allowed(peer.value)) {
        co_return make_serve_error(http::status::forbidden,
                                   json{{"error", "settlement API requires node auth or loopback"}},
                                   ServeErrorCode::service_unavailable);
    }
    co_return co_await ctp_service(query.value.account,
                                   "settlement.confirm_status",
                                   json{{"trading_day", query.value.trading_day}});
}

asio::awaitable<ServeResult<json>> HttpServer::RouteHandlers::settlement_confirm(
    Query<AccountQuery> query, SettlementConfirmRequest request, PeerAddress peer) {
    if (!account_api_allowed(peer.value)) {
        if (owner.audit_) {
            owner.audit_->record_detail(
                "settlement.confirm",
                "POST",
                "/settlement/confirm",
                403,
                {},
                json{{"account", query.value.account}, {"trading_day", request.trading_day}}
                    .dump());
        }
        co_return make_serve_error(
            http::status::forbidden,
            json{{"error", "settlement confirm requires node auth or loopback"}},
            ServeErrorCode::service_unavailable);
    }
    auto result = co_await ctp_service(
        query.value.account, "settlement.confirm", json{{"trading_day", request.trading_day}});
    if (owner.audit_) {
        const int status = result ? 200 : static_cast<int>(result.error().status);
        auto detail = json{{"account", query.value.account}, {"trading_day", request.trading_day}};
        if (!result) {
            detail["error"] = result.error().body.value("error", "settlement confirm failed");
        }
        owner.audit_->record_detail(
            "settlement.confirm", "POST", "/settlement/confirm", status, {}, detail.dump());
    }
    co_return result;
}

asio::awaitable<ServeResult<json>>
HttpServer::RouteHandlers::transfer_limits(Query<AccountQuery> query, PeerAddress peer) {
    if (!account_api_allowed(peer.value)) {
        co_return make_serve_error(http::status::forbidden,
                                   json{{"error", "transfer API requires node auth or loopback"}},
                                   ServeErrorCode::service_unavailable);
    }
    const double max_amount  = env_limit("TQSDK_TRANSFER_MAX_AMOUNT");
    const double daily_limit = env_limit("TQSDK_TRANSFER_DAILY_LIMIT");
    double       daily_used  = 0;
    {
        const std::string daily_key = query.value.account + "|" + utc_day();
        std::lock_guard   lock(transfer_mutex_);
        daily_used = transfer_daily_[daily_key];
    }
    co_return json{
        {"max_amount", max_amount}, {"daily_limit", daily_limit}, {"daily_used", daily_used}};
}

asio::awaitable<ServeResult<json>>
HttpServer::RouteHandlers::transfer_banks(Query<AccountQuery> query, PeerAddress peer) {
    if (!account_api_allowed(peer.value)) {
        co_return make_serve_error(http::status::forbidden,
                                   json{{"error", "transfer API requires node auth or loopback"}},
                                   ServeErrorCode::service_unavailable);
    }
    co_return co_await ctp_service(query.value.account, "transfer.banks", json::object());
}

asio::awaitable<ServeResult<json>>
HttpServer::RouteHandlers::transfer_registration(Query<TransferSerialQuery> query,
                                                 PeerAddress                peer) {
    if (!account_api_allowed(peer.value)) {
        co_return make_serve_error(http::status::forbidden,
                                   json{{"error", "transfer API requires node auth or loopback"}},
                                   ServeErrorCode::service_unavailable);
    }
    co_return co_await ctp_service(
        query.value.account, "transfer.registration", json{{"bank_id", query.value.bank_id}});
}

asio::awaitable<ServeResult<json>> HttpServer::RouteHandlers::transfer_balance(
    Query<AccountQuery> query, BankBalanceRequest request, PeerAddress peer) {
    if (!account_api_allowed(peer.value)) {
        co_return make_serve_error(http::status::forbidden,
                                   json{{"error", "transfer API requires node auth or loopback"}},
                                   ServeErrorCode::service_unavailable);
    }
    co_return co_await ctp_service(query.value.account,
                                   "transfer.bank_balance",
                                   json{{"bank_id", request.bank_id},
                                        {"bank_branch_id", request.bank_branch_id},
                                        {"bank_account", request.bank_account},
                                        {"bank_password", request.bank_password},
                                        {"id_card_type", request.id_card_type},
                                        {"id_card_no", request.id_card_no},
                                        {"customer_name", request.customer_name},
                                        {"currency_id", request.currency_id}});
}

asio::awaitable<ServeResult<json>> HttpServer::RouteHandlers::transfer_submit(
    Query<AccountQuery> query, TransferRequest request, PeerAddress peer) {
    auto audit_transfer =
        [&](int status, std::string_view error = {}, std::string_view order_id = {}) {
            if (!owner.audit_) {
                return;
            }
            json detail{{"account", query.value.account},
                        {"direction", request.direction},
                        {"amount", request.amount},
                        {"bank_id", request.bank_id},
                        {"idempotency_key", request.idempotency_key},
                        {"error", error},
                        {"order_id", order_id}};
            owner.audit_->record_detail(
                "transfer.submit", "POST", "/transfer", status, {}, detail.dump());
        };
    if (!account_api_allowed(peer.value)) {
        audit_transfer(403, "requires node auth or loopback");
        co_return make_serve_error(http::status::forbidden,
                                   json{{"error", "transfer API requires node auth or loopback"}},
                                   ServeErrorCode::service_unavailable);
    }
    if (request.idempotency_key.empty() || request.idempotency_key.size() > 128) {
        audit_transfer(400, "idempotency_key is required (1-128 chars)");
        co_return make_serve_error(http::status::bad_request,
                                   json{{"error", "idempotency_key is required (1-128 chars)"}},
                                   ServeErrorCode::invalid_body);
    }
    if (request.direction != "bank_to_future" && request.direction != "future_to_bank") {
        audit_transfer(400, "direction must be bank_to_future or future_to_bank");
        co_return make_serve_error(
            http::status::bad_request,
            json{{"error", "direction must be bank_to_future or future_to_bank"}},
            ServeErrorCode::invalid_body);
    }
    if (!std::isfinite(request.amount) || request.amount <= 0) {
        audit_transfer(400, "amount must be positive");
        co_return make_serve_error(http::status::bad_request,
                                   json{{"error", "amount must be positive"}},
                                   ServeErrorCode::invalid_body);
    }
    if (request.bank_id.empty() || request.bank_account.empty() || request.bank_password.empty()) {
        audit_transfer(400, "bank_id, bank_account and bank_password are required");
        co_return make_serve_error(
            http::status::bad_request,
            json{{"error", "bank_id, bank_account and bank_password are required"}},
            ServeErrorCode::invalid_body);
    }
    const std::string cache_key = query.value.account + "|" + request.idempotency_key;
    {
        std::lock_guard lock(transfer_mutex_);
        if (auto it = transfer_results_.find(cache_key); it != transfer_results_.end()) {
            audit_transfer(200, "idempotent replay", it->second.value("order_id", std::string{}));
            co_return it->second;
        }
    }
    const double max_amount = env_limit("TQSDK_TRANSFER_MAX_AMOUNT");
    if (max_amount > 0 && request.amount > max_amount) {
        audit_transfer(400, "amount exceeds TQSDK_TRANSFER_MAX_AMOUNT");
        co_return make_serve_error(
            http::status::bad_request,
            json{{"error", "amount exceeds TQSDK_TRANSFER_MAX_AMOUNT"}, {"max_amount", max_amount}},
            ServeErrorCode::invalid_body);
    }
    const double      daily_limit = env_limit("TQSDK_TRANSFER_DAILY_LIMIT");
    const std::string daily_key   = query.value.account + "|" + utc_day();
    if (daily_limit > 0) {
        std::lock_guard lock(transfer_mutex_);
        if (transfer_daily_[daily_key] + request.amount > daily_limit) {
            audit_transfer(429, "amount exceeds TQSDK_TRANSFER_DAILY_LIMIT");
            co_return make_serve_error(http::status::too_many_requests,
                                       json{{"error", "amount exceeds TQSDK_TRANSFER_DAILY_LIMIT"},
                                            {"daily_limit", daily_limit},
                                            {"daily_used", transfer_daily_[daily_key]}},
                                       ServeErrorCode::invalid_body);
        }
    }

    auto result = co_await ctp_service(query.value.account,
                                       "transfer.submit",
                                       json{{"direction", request.direction},
                                            {"bank_id", request.bank_id},
                                            {"bank_branch_id", request.bank_branch_id},
                                            {"bank_account", request.bank_account},
                                            {"bank_password", request.bank_password},
                                            {"amount", request.amount},
                                            {"customer_name", request.customer_name},
                                            {"id_card_type", request.id_card_type},
                                            {"id_card_no", request.id_card_no},
                                            {"currency_id", request.currency_id}});
    if (result) {
        nlohmann::json cached     = *result;
        cached["idempotency_key"] = request.idempotency_key;
        const auto order_id       = cached.value("order_id", std::string{});
        audit_transfer(200, {}, order_id);
        std::lock_guard lock(transfer_mutex_);
        if (transfer_results_.size() > 256) {
            transfer_results_.clear();
        }
        transfer_results_[cache_key] = cached;
        transfer_daily_[daily_key] += request.amount;
        co_return cached;
    }
    audit_transfer(502, result.error().body.value("error", std::string{"gateway transfer failed"}));
    co_return result;
}

asio::awaitable<ServeResult<json>>
HttpServer::RouteHandlers::transfer_serial(Query<TransferSerialQuery> query, PeerAddress peer) {
    if (!account_api_allowed(peer.value)) {
        co_return make_serve_error(http::status::forbidden,
                                   json{{"error", "transfer API requires node auth or loopback"}},
                                   ServeErrorCode::service_unavailable);
    }
    co_return co_await ctp_service(
        query.value.account, "transfer.serial", json{{"bank_id", query.value.bank_id}});
}

} // namespace serve
} // namespace tqsdk
