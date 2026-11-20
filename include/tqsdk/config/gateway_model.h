#pragma once

#include "tqsdk/config/common.h"

#include "tqsdk/base/util/runtime.h"
#include "tqsdk/gateway/auth/tq_auth.h"
#include "tqsdk/gateway/ctp/ctp_config.h"

namespace tqsdk {

/// gw 进程配置。engine 只描述行情/交易数据面，ctp 是真实柜台的叶子配置。
struct GatewayConfig {
    EngineConfig   engine;
    CtpConfig      ctp;
    TqAuth::Config tq_auth;
    RuntimeConfig  runtime;
};

} // namespace tqsdk
