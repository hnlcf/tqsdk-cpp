# Source ownership

The source tree is organized by component ownership, not by historical module
names. Public headers remain under the stable `include/tqsdk/<module>` paths;
new code should follow the ownership table below.

| Directory | Owner | Examples |
|---|---|---|
| `src/base/` | shared | util, logging, metrics, machine identity, HTTP download |
| `src/ipc/` | shared gw + node | protocol, channels, sessions, IPC client, remote gateways |
| `src/adapters/` | shared gw + node local modes | `gateway/sim`, `gateway/tq` adapters |
| `src/gateway/` | gw only | GatewayHost, services, TqAuth, CTP runtime |
| `src/node/` | node / backtest | TqApi, data merge/stores, serve, catalog, option, task/risk |
| `src/config/` | shared parsing + role factories | TOML parsing, gateway/node config factory variants |
| `src/backtest/` | backtest | BacktestEngine and C ABI |
| `apps/` | process entrypoints | `gw_main.cpp`, `node_main.cpp` |

`tqsdk_gateway` must never link `tqsdk_node`; `tqsdk_node` must not link the
gateway host. `tqsdk_node` may link `tqsdk_adapters` for in-process `sim`/`tq`
modes. `tqsdk_core` is a temporary compatibility umbrella and should not be
used by new code.
