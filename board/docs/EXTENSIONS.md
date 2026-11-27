# WASM 扩展系统

原生 Avalonia 端的插件运行时方案见 [NATIVE_PLUGINS.md](NATIVE_PLUGINS.md)；
本文档定义 Web/Tauri 侧已有的 ABI 与安全边界。

TQSDK 的扩展分为两层：

1. **Tauri 原生插件**：可信的系统能力，随应用编译；
2. **WASM 扩展**：不可信的指标/策略代码，运行时加载并沙箱执行。

用户扩展永远不允许下载 `.so`/`.dll`，也不允许直接访问网络、文件、DOM 或
交易接口。

## 1. 两种扩展

| kind | ABI | 运行位置 | 用途 |
|---|---|---|---|
| `indicator` | TQW1 | WebWorker 或 wasmtime | K 线平面数组 → 指标平面数组 |
| `strategy` | TQW2 | wasmtime | 行情/订单事件 → 动作流 |

浏览器图表指标继续使用 WebWorker；桌面端策略与离线指标使用 wasmtime。
两端使用同一份 Rust SDK 和线性内存 ABI。

## 2. TQW1 indicator ABI

```text
24-byte header:
  magic    u32 = "TQW1"
  abi      u32 = 1
  bars     u32
  params   u32
  outputs  u32
  reserved 4 bytes

params:   f64 * params
fields:   open/high/low/close/volume × bars f64
output:   outputs × bars f64
```

限制：

```text
bars      <= 20_000
params    <= 8
outputs   <= 16
imports   == 0
```

wasm exports：

```text
memory
alloc(size) -> ptr
dealloc(ptr, size)
run(input_ptr, input_len, output_ptr, output_capacity) -> bytes
```

现有 `board/extensions/indicator-sdk` 的 `export_indicator!` 生成这些导出。

## 3. TQW2 strategy ABI

TQW2 输入头：

```text
magic      u32 = "TQW2"
abi        u32 = 2
event_kind u32
payload_len u32
flags      u32
reserved   u32
payload    bytes
```

事件：

```text
INIT, BAR, TICK, ORDER_UPDATE, TIMER, SHUTDOWN
```

插件输出动作流，每条：

```text
action_kind u32
payload_len u32
payload
```

推荐动作 kind：`PLACE_ORDER`、`CANCEL_ORDER`、`EMIT_SIGNAL`、`LOG`。
宿主在提交任何动作前执行账户/风控/权限检查；插件不能直接报单。

## 4. Manifest

schema 2：

```json
{
  "schema": 2,
  "id": "ema6",
  "name": "EMA 多均线",
  "version": "0.3.0",
  "kind": "indicator",
  "abi": { "name": "tqsdk-indicator", "version": 1 },
  "entry": "ema6.wasm",
  "capabilities": [],
  "limits": {
    "max_bars": 20000,
    "max_memory_mb": 64,
    "max_fuel": 50000000,
    "epoch_ms": 500
  },
  "integrity": {
    "sha256": "...",
    "signature": "...",
    "public_key": "..."
  }
}
```

现有 schema 1 指标 manifest 仍可读取，`wasm` 字段会归一化为 `entry`。

`integrity.signature` 和 `public_key` 支持 hex 或 base64；签名内容为
`.wasm` 原始字节，算法为 Ed25519。

## 5. 安装目录与校验

```text
<app-data>/extensions/<id>@<version>/
  manifest.json
  plugin.wasm
  signature.ed25519 (可选)
```

安装流程：

1. 读取 manifest；
2. 检查 id、entry、kind、ABI；
3. 计算 SHA-256；
4. 有签名则使用 Ed25519 验证；
5. 检查 wasm 没有 imports；
6. 复制到 staging；
7. 原子 rename。

内置扩展位于 Tauri `resources/extensions/`，只读。

## 6. wasmtime 限制

`tqsdk-wasm-host`：

- `Config::consume_fuel(true)`；
- `Config::epoch_interruption(true)`；
- Store fuel/epoch deadline；
- 拒绝任何 import；
- 校验 alloc/dealloc/run/memory 导出；
- 严格校验输出长度；
- 不启用 WASI；
- 模块不直接访问文件、网络或时钟。

策略 SDK 使用 `tqsdk_strategy_sdk::export_strategy!`。

## 7. Rust crates

```text
board/extensions/host/crates/
  tqsdk-wasm-abi          TQW1/TQW2、manifest 公共类型
  tqsdk-wasm-host         wasmtime、registry、哈希/签名
  tqsdk-strategy-sdk      策略事件/动作 SDK
  tqsdk-extension-cli     hash/validate CLI
```

命令：

```bash
cargo test --workspace

cargo run -p tqsdk-extension-cli -- \
  hash ../../apps/web/public/plugins/ema6/ema6.wasm

cargo run -p tqsdk-extension-cli -- \
  validate ../../apps/web/public/plugins/ema6
```

## 8. 当前边界

- 浏览器仍只加载指标插件；策略插件只在桌面/wasmtime 执行；
- TQW2 的策略动作目前由宿主 API 提供，尚未接入自动交易调度器；
- 签名密钥的发布、吊销和插件市场属于后续产品化工作；
- 插件 UI 目前支持列表和目录安装，后续可接文件选择器和 `.tqplugin` 压缩包。
