#pragma once

#include "tqsdk/base/pch.h"

#include <functional>
#include <map>
#include <mutex>

namespace tqsdk::archive::detail {

/// archive 逻辑 service 注册表；/v1/services 的统一健康/指标入口。
class ServiceRegistry {
public:
    void register_service(std::string name, std::function<nlohmann::json()> status) {
        std::lock_guard lock(mutex_);
        services_[std::move(name)] = std::move(status);
    }

    nlohmann::json snapshot() const {
        std::lock_guard lock(mutex_);
        nlohmann::json  out = nlohmann::json::object();
        for (const auto& [name, status] : services_) {
            try {
                out[name] = status ? status() : nlohmann::json::object();
            } catch (const std::exception& e) {
                out[name] = nlohmann::json{{"error", e.what()}};
            }
        }
        return out;
    }

    std::optional<nlohmann::json> get(const std::string& name) const {
        std::lock_guard lock(mutex_);
        const auto      it = services_.find(name);
        if (it == services_.end()) {
            return std::nullopt;
        }
        try {
            return it->second ? it->second() : nlohmann::json::object();
        } catch (const std::exception& e) {
            return nlohmann::json{{"error", e.what()}};
        }
    }

private:
    mutable std::mutex                                     mutex_;
    std::map<std::string, std::function<nlohmann::json()>> services_;
};

} // namespace tqsdk::archive::detail
