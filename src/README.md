# Source ownership

The source tree is organized by component ownership, not by historical module
names. Public headers mirror the same ownership split:

```text
include/tqsdk/base/        shared domain/channel/util/types/constants
include/tqsdk/ipc/         shared IPC
include/tqsdk/adapters/    sim/tq/mock adapters
include/tqsdk/gateway/     gateway host/services/auth/CTP
include/tqsdk/node/        TqApi/data/serve/catalog/option/trading
include/tqsdk/config/      shared TOML parsing
include/tqsdk/node/config/ node engine factory
include/tqsdk/backtest/    backtest API
include/tqsdk/tqapi.h      public node facade
```

New code must include the ownership path directly; old flat module paths are not
kept as compatibility forwarding headers.

| Directory | Owner | Examples |
|---|---|---|
| `src/base/` | shared | util, logging, metrics, machine identity, HTTP download |
| `src/ipc/` | shared gw + node | protocol, channels, sessions, IPC client, remote gateways |
| `src/adapters/` | shared gw + node local modes | `sim`, `tq`, `mock` adapters; public headers in `include/tqsdk/adapters/` |
| `src/gateway/` | gw only | GatewayHost, services, TqAuth, CTP runtime |
| `src/node/` | node / backtest | TqApi, data merge/stores, serve, catalog, option, task/risk, node engine factory |
| `src/config/` | shared parsing | TOML parsing in config_parser.cpp |
| `src/backtest/` | backtest | BacktestEngine and C ABI |
| `apps/` | process entrypoints | `gw_main.cpp`, `node_main.cpp` |

`tqsdk_gateway` must never link `tqsdk_node`; `tqsdk_node` must not link the
gateway host or CTP. `tqsdk_node` links `tqsdk_adapters` for in-process
`sim`/`tq` modes. `tqsdk_config` contains parsing only and links only
`tqsdk_base`/`tqsdk_ipc`; the in-process engine factory is compiled into
`tqsdk_node`. `tqsdk_core` is only a compatibility umbrella and should not be
used by new code.

Dependency direction:

```text
base <- ipc <- adapters <- gateway
  ^       ^        ^
  |       |        +-- node
  |       +----------- config
  +------------------- node/config/backtest
```
