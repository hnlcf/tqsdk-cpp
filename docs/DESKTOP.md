# Tauri 桌面客户端

本项目的桌面形态使用 **Tauri 2 + Rust host** 包装现有 `web/` SolidJS 前端，
并由 Rust 管理 C++ `tqsdk-gw`/`tqsdk-node` sidecar。Web 端仍可单独运行，
桌面端不复制一套 UI。

## 1. 进程与边界

```text
Tauri WebView (SolidJS)
  ├─ REST  -> native desktop_http bridge -> 127.0.0.1 node
  ├─ WS    -> 127.0.0.1 node /stream (token)
  ├─ WebWorker WASM indicators
  └─ Tauri commands: runtime / extensions
Rust Tauri host
  ├─ Supervisor: gw + node
  ├─ token / port / log / config 管理
  ├─ wasmtime extension host
  └─ native dialog/log/single-instance
```

### 为什么 REST 走 Rust bridge

Tauri WebView 在部分 WebKitGTK 版本中会阻止从开发页面 origin 到 loopback
sidecar 的跨源 HTTP。桌面端因此把 REST 通过 `desktop_http` command 代理：

- REST 只走低频控制/快照，不经过 IPC 的高频行情；
- **WebSocket 仍直连 loopback**，保留实时行情性能；
- Rust bridge 只允许 `http://127.0.0.1:*` 和 `http://localhost:*`；
- token 仍由 node 校验，不把 sidecar 端口暴露到外网。

浏览器模式下不安装 bridge，直接使用原 `/api`/同源连接。

## 2. 启动流程

`src-tauri/src/lib.rs` 的 setup：

1. 读取资源目录和 app data 目录；
2. 生成 32 字节随机 token；
3. 选择空闲 IPC/HTTP 端口；
4. 渲染 `resources/config/gw.toml` 和 `node.toml`；
5. 启动 gw，再启动 node；
6. 轮询 node `/healthz`；
7. 把 `BootstrapResponse` 注入 WebView 的 initialization script；
8. 创建主窗口；
9. 前端在渲染前调用 `bootstrapDesktop()` 配置 API base/token。

如果 sidecar 启动失败，窗口仍会打开并注入
`window.__TQSDK_DESKTOP_ERROR__`；同时写入 app data 的
`bootstrap-error.txt`，避免出现没有解释的白屏。

## 3. 配置

开发/演示默认使用 `src-tauri/resources/config/` 中的 SimTd 模板。
正式 live 配置通过：

```bash
TQSDK_DESKTOP_CONFIG_DIR=/path/to/live-config
```

指向一个包含 `gw.toml` 和 `node.toml` 的目录。此时 supervisor 使用配置
自身的端口和凭据，不再写模板。node 的 `[serve.auth]` 应启用，并建议：

```toml
[serve.auth]
enabled = true
token_env = "TQSDK_SERVE_TOKEN"
allowed_origins = [
  "tauri://localhost",
  "http://tauri.localhost",
  "https://tauri.localhost",
]
```

## 4. 本地资源布局

```text
apps/desktop/src-tauri/
  src/
    bootstrap.rs
    commands.rs
    extensions.rs
    state.rs
    supervisor.rs
  resources/
    config/{gw,node}.toml
    bin/                 # 由 scripts/package_desktop.sh 复制
    extensions/ema6/     # 内置只读扩展
  capabilities/default.json
  tauri.conf.json
```

`resources/bin/` 不提交二进制和 `.so`；发布前运行：

```bash
./scripts/package_desktop.sh
```

脚本会复制 sidecar、TQSDK shared libs 和 CTP runtime，然后调用
`pnpm --dir apps/desktop build`。Linux bundle 产物位于：

```text
apps/desktop/target/release/bundle/deb/
apps/desktop/target/release/bundle/rpm/
```

## 5. Tauri commands

| command | 用途 |
|---|---|
| `bootstrap_runtime` | 启动/查询 sidecar 并返回 API base/token |
| `runtime_status` | 查询 gw/node PID 和 HTTP 状态 |
| `restart_runtime` | 先关闭再启动 sidecar |
| `shutdown_runtime` | 主动关闭 sidecar |
| `desktop_http` | WebView REST → loopback node |
| `desktop_diagnostic` | 写桌面网络/启动诊断 |
| `list_extensions` | 列出内置/用户 WASM 扩展 |
| `validate_extension` | 校验 manifest、哈希、签名和 ABI |
| `install_extension` | 原子安装扩展目录到 app data |
| `compute_indicator` | 在 wasmtime 中运行 indicator 扩展 |
| `run_strategy_event` | 在 wasmtime 中投递 strategy 事件并读取动作 |

命令实现见 `src-tauri/src/commands.rs`。Tauri capabilities 只开放实际需要的
core/dialog/log/shell 能力。

## 6. 扩展

扩展宿主由 `rust/crates/tqsdk-wasm-host` 提供：

- 只接受无 host imports 的 core wasm；
- wasmtime fuel/epoch/长度限制；
- 只允许 TQW1 indicator / TQW2 strategy ABI；
- manifest schema 1 和 2 兼容；
- 可选 SHA-256 和 Ed25519 校验；
- 安装时先校验源目录，再复制到 staging 后原子 rename。

浏览器指标仍在 `WebWorker` 中执行；桌面指标/策略可由 wasmtime 运行。
详见 [WASM_EXTENSIONS.md](WASM_EXTENSIONS.md)。

## 7. 开发命令

```bash
cd apps/desktop
pnpm install
pnpm dev          # tauri dev, 需要 web Vite 和 sidecar
pnpm build        # 打包

# 只检查 Rust/Tauri
cargo check --manifest-path src-tauri/Cargo.toml
```

开发 sidecar 可通过：

```bash
TQSDK_GW_BIN=/abs/path/tqsdk-gw \
TQSDK_NODE_BIN=/abs/path/tqsdk-node \
pnpm dev
```

## 8. 已验证与限制

已在本机验证：

- Tauri debug/release 启动；
- gw/node sidecar 启动、握手、token 鉴权；
- REST bridge `/healthz`/`/accounts` 返回 200；
- WS `/stream` 连接；
- Debian/RPM bundle 构建成功；
- WASM host 运行现有 `ema6.wasm`；
- CORS preflight、Allowed-Origin 和 foreign-origin 回归测试。

限制：

- AppImage 构建依赖 Tauri 下载 `AppRun`，本环境网络 TLS 中断，故未生成；
- 当前模板使用 SimTd 且 `[md].kind="none"`，所以默认没有行情；
  正式使用需用 `TQSDK_DESKTOP_CONFIG_DIR` 指向 live 配置；
- 任意面板停靠/完整 MDI 仍属于后续工作；
- 用户扩展的签名密钥发布流程尚未做产品化管理。
