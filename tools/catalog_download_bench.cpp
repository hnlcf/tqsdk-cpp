#include "tqsdk/base/pch.h"

#include "tqsdk/base/constants.h"
#include "tqsdk/base/util/http_download.h"
#include "tqsdk/gateway/auth/tq_auth.h"

#include <nlohmann/json.hpp>

#include <chrono>
#include <cstdlib>
#include <iostream>

namespace {

std::string env_or(const char* first, const char* second = nullptr) {
    if (const char* value = std::getenv(first); value != nullptr && *value != '\0') {
        return value;
    }
    if (second != nullptr) {
        if (const char* value = std::getenv(second); value != nullptr && *value != '\0') {
            return value;
        }
    }
    return {};
}

double elapsed_ms(std::chrono::steady_clock::time_point begin) {
    return std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - begin)
        .count();
}

} // namespace

int main(int argc, char** argv) {
    std::string url             = "https://openmd.shinnytech.com/t/md/symbols/symbol.json";
    bool        parse           = false;
    bool        compare_plain   = false;
    int         timeout_seconds = 180;

    for (int i = 1; i < argc; ++i) {
        const std::string_view arg = argv[i];
        if (arg == "--parse") {
            parse = true;
        } else if (arg == "--compare-plain") {
            compare_plain = true;
        } else if (arg.starts_with("--url=")) {
            url = std::string(arg.substr(6));
        } else if (arg.starts_with("--timeout=")) {
            timeout_seconds = std::max(1, std::atoi(std::string(arg.substr(10)).c_str()));
        } else if (arg == "--help" || arg == "-h") {
            std::cout << "usage: " << argv[0]
                      << " [--url=URL] [--parse] [--compare-plain] [--timeout=SECONDS]\n"
                         "env: TQ_AUTH_USER/TQ_USERNAME, TQ_AUTH_PASSWORD/TQ_PASSWORD, "
                         "TQ_AUTH_URL\n";
            return 0;
        } else {
            std::cerr << "unknown argument: " << arg << "\n";
            return 2;
        }
    }

    const auto user = env_or("TQ_AUTH_USER", "TQ_USERNAME");
    const auto pass = env_or("TQ_AUTH_PASSWORD", "TQ_PASSWORD");
    if (user.empty() || pass.empty()) {
        std::cerr << "missing TQ_AUTH_USER/TQ_USERNAME or TQ_AUTH_PASSWORD/TQ_PASSWORD\n";
        return 2;
    }

    tqsdk::TqAuth::Config auth_config;
    auth_config.enabled   = true;
    auth_config.user_name = user;
    auth_config.password  = pass;
    if (const auto auth_url = env_or("TQ_AUTH_URL"); !auth_url.empty()) {
        auth_config.auth_url = auth_url;
    }

    tqsdk::TqAuth auth(std::move(auth_config));
    const auto    login_begin = std::chrono::steady_clock::now();
    const bool    logged_in   = auth.login();
    const double  login_ms    = elapsed_ms(login_begin);
    if (!logged_in) {
        std::cerr << "login failed after " << login_ms << " ms: " << auth.last_error() << "\n";
        return 3;
    }
    const auto authorization = auth.authorization_header();
    if (authorization.empty()) {
        std::cerr << "login succeeded but authorization header is empty\n";
        return 3;
    }

    std::cout << "login_ms=" << login_ms << "\n";
    std::cout << "url=" << url << "\n";

    const auto run = [&](std::string_view label, const tqsdk::util::HttpHeaders& headers) -> bool {
        const auto begin  = std::chrono::steady_clock::now();
        auto       result = tqsdk::util::http_get(
            url, auth.user_agent(), std::chrono::seconds(timeout_seconds), headers);
        const double download_ms = elapsed_ms(begin);
        if (!result) {
            std::cerr << label << ": failed after " << download_ms
                      << " ms: " << result.error().detail << " ("
                      << tqsdk::util::http_error_name(result.error().code) << ")\n";
            return false;
        }
        const auto   bytes          = result->size();
        const double mib            = static_cast<double>(bytes) / (1024.0 * 1024.0);
        const double mib_per_second = download_ms > 0.0 ? mib / (download_ms / 1000.0) : 0.0;
        std::cout << label << ": bytes=" << bytes << " (" << mib << " MiB) time_ms=" << download_ms
                  << " speed_mib_s=" << mib_per_second;
        if (parse) {
            try {
                const auto doc = nlohmann::json::parse(*result);
                std::cout << " json_ok=true entries=" << (doc.is_object() ? doc.size() : 0);
            } catch (const std::exception& e) {
                std::cout << " json_ok=false error=" << e.what();
            }
        }
        std::cout << "\n";
        return true;
    };

    tqsdk::util::HttpHeaders headers;
    headers.emplace("Authorization", authorization);
    if (!run("gzip-decoded", headers)) {
        return 4;
    }

    if (compare_plain) {
        // 显式覆盖下载器默认的 Accept-Encoding: gzip，用于对照未压缩传输。
        auto plain_headers               = headers;
        plain_headers["Accept-Encoding"] = "identity";
        if (!run("plain", plain_headers)) {
            return 5;
        }
    }
    return 0;
}
