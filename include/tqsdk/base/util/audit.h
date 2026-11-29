#pragma once

#include "tqsdk/base/pch.h"

namespace tqsdk {
namespace audit {

struct Options {
    bool        enabled   = false;
    std::string file      = "logs/audit.log";
    std::size_t max_bytes = 10 * 1024 * 1024;
    std::size_t max_files = 5;
};

/// Append-only JSONL audit logger. It never accepts request bodies or
/// credentials; callers only pass event/method/target/status/remote.
class Log {
public:
    explicit Log(Options options);
    ~Log();

    Log(const Log&)            = delete;
    Log& operator=(const Log&) = delete;

    bool enabled() const noexcept { return enabled_; }

    void record(std::string_view event,
                std::string_view method,
                std::string_view target,
                int              status,
                std::string_view remote = {});

    /// 业务审计：detail 必须是 JSON object 字符串，且不得包含密码/认证码。
    /// 解析失败时按普通字符串保存；日志层仍会再做一次敏感字段脱敏。
    void record_detail(std::string_view event,
                       std::string_view method,
                       std::string_view target,
                       int              status,
                       std::string_view remote,
                       std::string_view detail);

private:
    bool                            enabled_ = false;
    std::string                     name_;
    std::shared_ptr<spdlog::logger> logger_;
};

} // namespace audit
} // namespace tqsdk
