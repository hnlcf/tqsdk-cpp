#include "tqsdk/gateway/tq_auth_service.h"

#include "tqsdk/base/util/metrics.h"
#include "tqsdk/gateway/auth/tq_auth.h"

namespace tqsdk {

using json = nlohmann::json;

TqAuthService::TqAuthService(std::shared_ptr<TqAuth> auth, asio::any_io_executor ex)
    : auth_(std::move(auth)) {
    (void)ex;
}

TqAuthService::~TqAuthService() {
    shutdown();
    worker_.join();
}

void TqAuthService::shutdown() noexcept {
    if (stopping_.exchange(true, std::memory_order_acq_rel)) {
        return;
    }
    worker_.stop();
}

asio::awaitable<ipc::ServiceResponse> TqAuthService::handle(const ipc::ServiceRequest& request) {
    metrics::inc("auth.requests");
    if (stopping_.load(std::memory_order_acquire)) {
        metrics::inc("auth.errors");
        co_return ipc::ServiceResponse{
            request.rid, false, json::object(), "auth service is shutting down"};
    }
    // co_spawn 到专属 worker；TqAuth 的同步网络调用不会占用 gateway_ex。
    // worker 已 stop 时 co_spawn 会失败，因此把它转成稳定的协议错误。
    try {
        auto response = co_await asio::co_spawn(
            worker_,
            [this, request]() -> asio::awaitable<ipc::ServiceResponse> {
                if (stopping_.load(std::memory_order_acquire)) {
                    co_return ipc::ServiceResponse{
                        request.rid, false, json::object(), "auth service is shutting down"};
                }
                co_return handle_sync(request);
            },
            asio::use_awaitable);
        if (!response.ok) {
            metrics::inc("auth.errors");
        }
        co_return response;
    } catch (const std::exception& e) {
        co_return ipc::ServiceResponse{request.rid,
                                       false,
                                       json::object(),
                                       fmt::format("auth worker unavailable: {}", e.what())};
    }
}

ipc::ServiceResponse TqAuthService::handle_sync(const ipc::ServiceRequest& request) {
    ipc::ServiceResponse response;
    response.rid = request.rid;

    if (!auth_) {
        response.error = "TqAuth is not configured";
        return response;
    }

    if (request.method == "snapshot") {
        const auto& cfg = auth_->config();
        std::string auth_id;
        std::string product_type;
        int         expire_days = 0;
        if (cfg.enabled) {
            auth_id      = auth_->auth_id();
            product_type = auth_->product_type();
            expire_days  = auth_->expire_days_left();
        }
        // 通用快照刻意不返回 Bearer token。目录下载需要 token 时必须走
        // 独立的 catalog_token 方法，便于服务端开关和审计。
        response.result = json{
            {"enabled", cfg.enabled},
            {"logged_in", auth_->logged_in()},
            {"user_name", cfg.user_name},
            {"user_agent", auth_->user_agent()},
            {"auth_id", std::move(auth_id)},
            {"product_type", std::move(product_type)},
            {"expire_days", expire_days},
            {"grants", cfg.enabled ? auth_->grants_json() : std::string{}},
            {"last_error", auth_->last_error()},
            {"catalog_token_enabled", cfg.allow_catalog_token},
        };
        response.ok = true;
        return response;
    }

    if (request.method == "catalog_token") {
        const auto& cfg = auth_->config();
        if (!cfg.enabled) {
            response.error = "TqAuth is disabled";
            return response;
        }
        if (!cfg.allow_catalog_token) {
            response.error = "catalog token export is disabled";
            return response;
        }
        if (request.params.value("purpose", std::string{}) != "instrument_catalog") {
            response.error = "catalog token purpose must be 'instrument_catalog'";
            return response;
        }
        auto authorization = auth_->authorization_header();
        if (authorization.empty()) {
            response.error =
                auth_->last_error().empty() ? "no valid authorization token" : auth_->last_error();
            return response;
        }
        // 不记录 token 本身，只记录授权行为。
        metrics::inc("auth.catalog_tokens");
        SPDLOG_INFO("[auth] issued catalog token rid={}", request.rid);
        response.result = json{{"authorization", std::move(authorization)},
                               {"expire_days", auth_->expire_days_left()}};
        response.ok     = true;
        return response;
    }

    if (request.method == "login") {
        auth_->init(request.params.value("mode", std::string("real")));
        const auto result = auth_->login_result();
        if (!result) {
            response.error = result.error().detail;
            return response;
        }
        response.ok = true;
        return response;
    }

    if (request.method == "refresh") {
        if (!auth_->refresh()) {
            response.error = auth_->last_error();
            return response;
        }
        response.ok = true;
        return response;
    }

    if (request.method == "md_url") {
        auto url = auth_->get_md_url(request.params.value("stock", false),
                                     request.params.value("backtest", false));
        if (!url) {
            response.error = auth_->last_error();
            return response;
        }
        response.result = json{{"url", *url}};
        response.ok     = true;
        return response;
    }

    if (request.method == "td_url") {
        const auto broker_name = request.params.value("broker_name", std::string{});
        const auto account_id  = request.params.value("account_id", std::string{});
        auto       url         = auth_->get_td_url(broker_name, account_id);
        if (!url) {
            response.error = auth_->last_error();
            return response;
        }
        response.result = json{{"url", url->url},
                               {"broker_type", url->broker_type},
                               {"smtype", url->smtype},
                               {"smconfig", url->smconfig}};
        response.ok     = true;
        return response;
    }

    if (request.method == "add_account") {
        const auto account_id = request.params.value("account_id", std::string{});
        if (!auth_->add_account(account_id)) {
            response.error = auth_->last_error();
            return response;
        }
        response.ok = true;
        return response;
    }

    response.error = fmt::format("unknown auth method '{}'", request.method);
    return response;
}

} // namespace tqsdk
