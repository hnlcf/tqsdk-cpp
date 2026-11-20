#pragma once

/// 兼容入口：新代码应按角色直接包含 common/gateway_model/node_model。
/// 保留此聚合头是为了不破坏已有 include 和安装后的 API。
#include "tqsdk/config/common.h"
#include "tqsdk/config/gateway_model.h"
#include "tqsdk/config/node_model.h"
