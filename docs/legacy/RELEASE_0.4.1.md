# TQSDK C++ 0.4.1 Release Notes

## 主题

这一版的主题是 **源码/公共头文件按组件所有权重构**，并把 `tqsdk_core`
拆成可独立链接的组件库。对外行为保持稳定，但源码 include 路径和 CMake
target 有明确的迁移说明。

## 主要变化

### 目录与公共头文件

源码按所有权重组：

```text
src/base/       共享 domain/channel/util/types/constants
src/ipc/        共享 IPC transport/session/client/remote gateways
src/adapters/   sim/tq/mock 适配器
src/gateway/    GatewayHost、services、TqAuth、CTP
src/node/       TqApi、data、serve、catalog、option、task/risk
src/config/     共享配置解析
src/backtest/   BacktestEngine / C ABI
```

公共头文件采用相同的层级：

```text
include/tqsdk/base/
include/tqsdk/ipc/
include/tqsdk/adapters/
include/tqsdk/gateway/
include/tqsdk/node/
include/tqsdk/config/
include/tqsdk/backtest/
```

`include/tqsdk/tqapi.h` 保留为 node API 的公共 facade。旧扁平路径不再提供
兼容转发头；新代码必须直接使用归属目录。

### 组件库

`tqsdk_core` 不再是所有实现的单库，拆出：

```text
tqsdk_base
tqsdk_ipc
tqsdk_adapters
tqsdk_gateway
tqsdk_node
tqsdk_config
tqsdk_backtest
tqsdk_core      # 兼容 umbrella
```

关键边界：

- `tqsdk-gw` 不链接 `tqsdk_node`；
- `tqsdk-node` 不链接 gateway host 或 CTP；
- in-process sim/tq factory 归入 tqsdk_node；
- `tqsdk_config` 只包含共享 TOML 解析，链接 base/ipc；
- 新增 `ComponentBoundary` CTest 校验动态库依赖方向。

### 配置文件拆分

删除 `src/config/tqapi_factory.cpp` 和角色宏方案，拆成：

```text
include/tqsdk/config/parse.h
src/config/config_parser.cpp
include/tqsdk/node/config/node_engine_factory.h
src/node/config/node_engine_factory.cpp
```

网关只需要 `parse.h`；node 需要 `parse.h` + `node_engine_factory.h`。
`make_ipc_tls_options` 下沉到 `ipc/tls_options.h`。

### 配置与打包

- `config/gw.toml`、`config/node.toml` 改为入口内联 `[ipc.<key>]`，与
  `scripts/run_live.sh` 生成的配置形式一致；
- 独立 `config/ipc/<key>.toml` 支持新的 `[ipc.<key>]` fragment，同时保留
  历史 `[ipc]` fragment 兼容；
- CMake install 和 `scripts/package_release.sh` 都会排除
  `*.real.toml`，避免把本地真实凭据打进发布包；
- `ConfigPublishRegression` 增加“安装包不得包含 `.real.toml`”断言。

## 验证

- CTest：403/403（2 项 `TqMdNetwork` 网络测试按环境跳过）
- `ComponentBoundary`：通过
- Web unit：30/30
- Web build：通过
- Playwright E2E：8/8
- 安装目录 `tqsdk-gw --version` / `tqsdk-node --version`：通过
- 容器镜像 `tqsdk:0.4.1`：构建通过，`TQSDK_ROLE=all` 使用本地 SimTd；
  `/healthz` 和 `/api/accounts` smoke 通过
- Sanitizer：ASan/UBSan/TSan 的 402 个 C++ 测试通过；Python 21/21 在显式
  sanitizer runtime preload 下通过
- 编译产物组件库：base/ipc/adapters/gateway/node/config/backtest/core
- 编译 warning：0（显式处理 `IpcResult` 的 nodiscard 返回值）
- SimNow B 压力测试：partial fill 39/39、cancel race 5/5、资金拒绝、风控拒绝均通过

## 兼容性

公共头文件路径和 CMake target 发生变化。迁移建议：

```cpp
// 旧
#include "tqsdk/tqapi.h"
#include "tqsdk/data/kline_store.h"

// 新
#include "tqsdk/tqapi.h"                 // facade 仍可保留
#include "tqsdk/node/data/kline_store.h"
```

CMake 新代码应链接角色 target，而不是继续使用 `tqsdk_core`：

```cmake
target_link_libraries(app PRIVATE tqsdk_node tqsdk_config)
target_link_libraries(gateway PRIVATE tqsdk_gateway tqsdk_config)
```

## Release

- Tag：`v0.4.1`
- GitHub Release：https://github.com/hnlcf/tqsdk-cpp/releases/tag/v0.4.1
- 包内容由 `scripts/package_release.sh` 生成到 `dist/`，包含 DEB/RPM/TGZ、
  libs/dev、container image、Python wheel 和 `SHA256SUMS`。

## 已知限制

- 旧扁平 include 路径已移除，外部项目需要按上述路径迁移。
- `tqsdk_core` 仅作为兼容 umbrella 保留。
- CTP 真实连续交易日矩阵/7 天 soak 仍依赖自然交易日。
- Windows CTP 尚未验证。
- TQ real TD 穿透监管采集受宿主机 DMI/`/dev/mem` 权限限制。
