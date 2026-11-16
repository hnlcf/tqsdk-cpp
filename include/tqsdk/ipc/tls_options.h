#pragma once

#include "tqsdk/config/model.h"
#include "tqsdk/ipc/tls_channel.h"

namespace tqsdk {

/// 从配置角色证书生成 IPC TLS options。
ipc::TlsOptions make_ipc_tls_options(const IpcConfig& ipc, bool gateway);

} // namespace tqsdk
