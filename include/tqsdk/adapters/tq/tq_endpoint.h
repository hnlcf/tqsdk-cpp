#pragma once

#include "tqsdk/base/pch.h"

namespace tqsdk::adapters::tq {

/// TQ MD 连接公共端点。archive 长历史连接与 gw 实时/短历史连接共享这一
/// 配置结构，避免两边各自维护 host/port/path/CA 语义。
struct TqEndpoint {
    std::string              host = "free-openmd.shinnytech.com";
    std::string              port = "443";
    std::string              path = "/t/md/front/mobile";
    std::string              ca_file;
    std::vector<std::string> fallback_hosts;
};

} // namespace tqsdk::adapters::tq
