# Tauri 桌面客户端

桌面形态使用 **Tauri 2 + Rust host** 包装 `board/apps/web` 的 SolidJS UI，
并由 Rust 管理 C++ sidecar 或远端 node。Web 端仍可单独运行，桌面端不复制
一套 UI。

## 1. 进程与边界

```text
Tauri WebView (SolidJS)
  ├─ REST  -> native desktop_http bridge -> 当前 node
  ├─ WS    -> 当前 node /stream（直连，不经过 Rust）
  ├─ WebWorker WASM indicators
  └─ Tauri commands: runtime / connection / extensions
Rust Tauri host
  ├─ 本地模式：Supervisor 启动 gw + node
  ├─ 远端模式：不启动 sidecar，bridge 只放行已注册 node origin
  ├─ token / port / log / config 管理
  ├─ wasmtime extension host
  └─ native dialog/log/single-instance
```

### 为什么 REST 走 Rust bridge

Tauri WebView 在部分 WebKitGTK 版本中会阻止从开发页面 origin 到 loopback
sidecar 的跨源 HTTP。桌面端因此把 REST 通过 `desktop_http` command 代理：

- REST 只走低频控制/快照，高频行情仍走 WebSocket；
- **WebSocket 直连 node**，不经过 Rust；
- bridge 只允许 loopback 和当前显式注册的远端 node origin；
- 拒绝 URL 内嵌凭据、非 http(s)、重定向；
- 请求体上限 8 MiB，响应体上限 32 MiB；
- token 仍由 node 校验，sidecar 端口不会暴露到外网。

浏览器模式不安装 bridge，使用 `/api` 同源代理或远端 node 的 CORS。
完整数据图见 [DATA_FLOW.md](DATA_FLOW.md)。

## 2. 启动模式

### 2.1 本地 sidecar（默认）

`src-tauri/src/bootstrap.rs::start_runtime`：

1. 读取资源目录和 app data 目录；
2. 若未配置远端：生成 32 字节随机 token；
3. 选择空闲 IPC/HTTP 端口；
4. 渲染 `resources/config/gw.toml` 和 `node.toml`；
5. 启动 gw，再启动 node；
6. 轮询 node `/healthz`；
7. 返回 `{mode:"local", api_base, token, runtime}`；
8. 初始化脚本注入 bootstrap，创建主窗口；
9. 前端在渲染前调用 `bootstrapDesktop()`。

### 2.2 远端 node

以下任一配置会跳过本地 sidecar：

```bash
TQSDK_NODE_URL=http://node-host:18081 \
TQSDK_NODE_TOKEN='<token>' \
/opt/tqsdk-board/bin/tqsdk-board
```

或 `<app-data>/connection.json`：

```json
{
  "mode": "remote",
  "api_base": "http://node-host:18081",
  "token_env": "TQSDK_REMOTE_TOKEN"
}
```

- `TQSDK_DESKTOP_CONNECTION_FILE` 可指定其他 JSON 路径；
- `mode:"local"` 强制本地 sidecar；
- `api_base` 必须是 http(s)，不能带 query/fragment/凭据；
- token 建议用 `token_env`，避免落盘；
- UI 顶栏「节点」保存后会写 `connection.json` 并调用 `restart_runtime`，
  当前进程停止本地 sidecar，下次启动直接进入远端模式；
- 远端不可达时窗口仍打开，由前端显示断线/重连状态。

启动失败会写 app data 的 `bootstrap-error.txt`，并注入
`window.__TQSDK_DESKTOP_ERROR__`，避免无解释白屏。

## 3. 本地配置

开发/演示默认使用 `src-tauri/resources/config/` 中的 SimTd 模板。
正式 live 配置通过：

```bash
TQSDK_DESKTOP_CONFIG_DIR=/path/to/live-config
```

目录必须包含 `gw.toml` 和 `node.toml`。此时 supervisor 使用配置自身的端口，
不再写模板。node 的 `[serve.auth]` 建议：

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

## 4. 资源布局

```text
board/apps/desktop/src-tauri/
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

`resources/bin/` 不提交二进制和 `.so`。发布前：

```bash
# 默认 DEB/RPM
./scripts/package_desktop.sh --build-dir build-ui

# 追加 AppImage
./scripts/package_desktop.sh --build-dir build-ui --formats deb,rpm,appimage
```

脚本会：

1. 复制 sidecar、TQSDK shared libs 和 CTP runtime；
2. 执行 `tauri build --no-bundle`；
3. 组装 `/opt/tqsdk-board` staging；
4. 生成 DEB/RPM；
5. 请求 `appimage` 时组装 `usr/AppDir` 并调用 appimagetool。

AppImage 工具按 `TQSDK_APPIMAGETOOL`、仓库根目录/`tools/` 下的
`appimagetool-<arch>.AppImage`、`PATH` 顺序查找；使用
`--appimage-extract-and-run`，构建机不需要 FUSE。

产物：

```text
dist/stage/tqsdk-board-desktop-<version>/
dist/stage/tqsdk-board-appimage-<version>/
dist/tqsdk-board_<version>_amd64.deb
dist/tqsdk-board-<version>-1.x86_64.rpm
dist/tqsdk-board-<version>-x86_64.AppImage
```

AppImage 内部布局：

```text
tqsdk-board.desktop
tqsdk-board.png
AppRun
usr/bin/tqsdk-board
usr/lib/tqsdk-board/resources/{config,bin,extensions}
```

AppDir 的 `usr/bin/../lib/tqsdk-board` 正好满足 Tauri 的
`resource_dir = exe_dir/../lib/<productName>`，因此 AppImage 不需要安装即可
找到 sidecar、配置和扩展。

`resources/bin` 保留 `.so -> .so.0 -> .so.X.Y.Z` 的符号链接层级；打包脚本会
先清理上一轮遗留副本，因此同一份 ELF 不会在 DEB/RPM/AppImage 中被复制三次。

运行：

```bash
chmod +x dist/tqsdk-board-0.4.2-x86_64.AppImage
./dist/tqsdk-board-0.4.2-x86_64.AppImage

# 无 FUSE 的容器/CI
./dist/tqsdk-board-0.4.2-x86_64.AppImage --appimage-extract-and-run
```

AppImage 不内置 GTK/WebKitGTK；目标机仍需安装 WebKitGTK 4.1/GTK3 运行库，
与 DEB/RPM 的运行时依赖一致。

安装布局：

```text
/opt/tqsdk-board/bin/tqsdk-board
/opt/tqsdk-board/lib/tqsdk-board/resources/{config,bin,extensions}
/usr/bin/tqsdk-board -> /opt/tqsdk-board/bin/tqsdk-board
/usr/share/applications/tqsdk-board.desktop
/usr/share/icons/hicolor/128x128/apps/tqsdk-board.png
```

Tauri 的资源目录解析规则是 `exe_dir/../lib/<productName>`。`productName`
固定为 `tqsdk-board`，因此这里没有空格路径。

## 5. Tauri commands

| command | 用途 |
|---|---|
| `bootstrap_runtime` | 返回当前本地/远端 bootstrap |
| `runtime_status` | 查询 mode、PID 和 HTTP 状态 |
| `restart_runtime` | 重新读取连接配置并切换运行模式 |
| `shutdown_runtime` | 主动关闭本地 sidecar |
| `desktop_http` | WebView REST → 当前 node（允许列表） |
| `desktop_register_endpoint` | 注册远端 node origin |
| `desktop_probe_endpoint` | 保存前检测 node `/healthz` |
| `desktop_save_connection` | 写入/删除 `connection.json` |
| `desktop_diagnostic` | 写桌面网络/启动诊断 |
| `list_extensions` | 列出内置/用户 WASM 扩展 |
| `validate_extension` | 校验 manifest、哈希、签名和 ABI |
| `install_extension` | 原子安装扩展目录到 app data |
| `compute_indicator` | 在 wasmtime 中运行 indicator 扩展 |
| `run_strategy_event` | 在 wasmtime 中投递 strategy 事件并读取动作 |

命令实现见 `src-tauri/src/commands.rs`。Tauri capabilities 只开放实际需要的
core/dialog/log/shell 能力。

## 6. 扩展

扩展宿主由 `board/extensions/host/crates/tqsdk-wasm-host` 提供：

- 只接受无 host imports 的 core wasm；
- wasmtime fuel/epoch/长度限制；
- 只允许 TQW1 indicator / TQW2 strategy ABI；
- manifest schema 1 和 2 兼容；
- 可选 SHA-256 和 Ed25519 校验；
- 安装时先校验源目录，再复制到 staging 后原子 rename。

浏览器指标仍在 `WebWorker` 中执行；桌面指标/策略可由 wasmtime 运行。
详见 [EXTENSIONS.md](EXTENSIONS.md)。

## 7. 字体与高 DPI

- WebView 加载同一份 `@font-face`：Roboto + SimSun 子集；
- 基础字号 16px，行高 1.5；WebKitGTK 显式 `text-size-adjust: 100%`；
- 窗口默认 `set_zoom(1.05)`，并启用 Tauri zoom hotkeys；
- 默认窗口 1600×960、最小 1280×800；高度 ≥780px 时终端锁定视口，
  右侧下单/盘口/成交栏独立滚动，避免底部面板被系统窗口裁掉；
- 已知字体缺失时回退 Noto Sans CJK SC，不阻塞渲染；
- 系统缩放（GDK_SCALE / compositor）由 WebKitGTK 自动跟随；
- Playwright 有 `devicePixelRatio=1.5`、字体实际加载和右栏可达性断言；
- 字体重新生成见 `board/scripts/prepare-fonts.sh` 和
  `board/apps/web/public/fonts/README.md`。

## 8. 开发命令

```bash
# 仓库根目录
pnpm --dir board install
pnpm --dir board desktop:dev

# 只检查 Rust/Tauri
pnpm --dir board desktop:check
(cd board/apps/desktop && cargo test --workspace)
```

开发 sidecar 可通过：

```bash
TQSDK_GW_BIN=/abs/path/tqsdk-gw \
TQSDK_NODE_BIN=/abs/path/tqsdk-node \
pnpm --dir board desktop:dev
```

## 9. 已验证与限制

已验证：

- Tauri debug/release 编译；
- 本地 sidecar 启动、握手、token 鉴权；
- REST bridge `/healthz`/`/accounts` 返回 200；
- WS `/stream` 连接；
- CORS preflight、Allowed-Origin 和 foreign-origin 回归；
- 自定义 `/opt/tqsdk-board` DEB/RPM 布局；
- WASM host 运行内置 `ema6.wasm`；
- 远端连接配置与 bridge allowlist 单测。

限制：

- AppImage 需要 Tauri 下载 AppRun，本环境 TLS 曾被中断，未作为发布目标；
- 默认模板使用 SimTd 且 `[md].kind="none"`，默认没有真实行情；
  正式使用需 `TQSDK_DESKTOP_CONFIG_DIR` 指向 live 配置；
- 任意面板停靠/完整 MDI 仍属于后续工作；
- 用户扩展签名密钥发布流程尚未产品化；
- 桌面包 RPM 构建跳过 `check-rpaths`，因为随包 sidecar 由 release build
  带入构建目录 RPATH；运行时仍通过 supervisor 注入的 `LD_LIBRARY_PATH`
  找到同目录库。后续可在 release build 中统一改成 `$ORIGIN`。
