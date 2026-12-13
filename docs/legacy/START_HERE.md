# 从这里开始

这份文档只解决三件事：**怎么构建、怎么配置、怎么启动**。更深的协议和模块
细节见 [docs/README.md](README.md)。

## 1. 三个角色

```text
tqsdk-gw      接入进程：Tq 行情 / CTP / Sim 交易，持有账号密码
tqsdk-node    数据与 API 进程：REST + WebSocket，持仓/委托/行情/缓存
TQSDK Board   前端：SolidJS Web UI + 可选 Tauri 桌面壳
```

三者可以分开部署：

```text
机器 A: tqsdk-gw
机器 B: tqsdk-node  ──HTTP/WS──►  机器 C: TQSDK Board（浏览器或桌面）
```

Board 只依赖 node 的 HTTP/WS 地址，不要求 node 和 Board 在同一台机器。

## 2. 仓库目录

```text
apps/                       gw_main.cpp / node_main.cpp
include/tqsdk/              C++ 公共头文件
src/                        C++ 实现
config/                     可直接使用的 TOML 示例
deploy/                     systemd / nginx / Caddy / 容器 / 打包模板
board/                      TQSDK Board 前端工作区（Web/Tauri/插件/宿主）
docs/                       系统文档
scripts/                    构建、启动、验收、打包脚本
tests/                      GTest / E2E / fuzz
```

前端源码统一在 `board/`，不再从仓库根目录的 `web/`、`wasm/`、`rust/` 启动：

```text
board/apps/web              SolidJS UI（包名 tqsdk-board）
board/apps/desktop          Tauri 2 桌面壳（包名 tqsdk-board-desktop）
board/extensions/plugins    指标 WASM 插件
board/extensions/host       Rust wasmtime 扩展宿主
board/docs                  前端/桌面/数据流/指标文档
```

## 3. 构建

### 3.1 C++

```bash
cmake --preset ui-dev
cmake --build --preset ui-dev
ctest --test-dir build-ui --output-on-failure
```

CTP 构建见 [OPERATIONS.md](OPERATIONS.md) 和 [CTP.md](CTP.md)。运行时二进制在
`build-ui/tqsdk-gw`、`build-ui/tqsdk-node`。

### 3.2 Board

```bash
pnpm --dir board install
pnpm --dir board typecheck
pnpm --dir board test
pnpm --dir board build
```

### 3.3 桌面壳

```bash
pnpm --dir board desktop:check
pnpm --dir board desktop:dev
./scripts/package_desktop.sh --build-dir build-ui
```

## 4. 配置

### 4.1 配置从哪里读

`tqsdk-gw -c <路径>` 和 `tqsdk-node -c <路径>` 的 `-c` 可以指向：

- 一个 TOML 文件：`-c config/gw.toml`
- 一个目录：`-c config`（读取目录下 `gw.toml` 或 `node.toml`）

`[include].files` 相对于当前 TOML 文件，后面的覆盖前面的。完整模型见
[CONFIG.md](CONFIG.md)。

### 4.2 本地 Sim 最小配置

仓库自带的 `config/gw.toml` + `config/node.toml` 默认：

- gw：Tq 行情 + SimTd 模拟交易；
- node：`127.0.0.1:18081`，IPC 组 `gw-a` 连接 `127.0.0.1:4321`；
- 不启用 HTTP 认证（只适合本机开发）。

启动：

```bash
./build-ui/tqsdk-gw -c config
sleep 1
./build-ui/tqsdk-node -c config
```

验证：

```bash
curl -s http://127.0.0.1:18081/healthz
curl -s http://127.0.0.1:18081/readyz
curl -s http://127.0.0.1:18081/accounts
```

### 4.3 Live（CTP）

```bash
cp config/live.local.env.example config/live.local.env
chmod 600 config/live.local.env
$EDITOR config/live.local.env
./scripts/run_live.sh --build          # 只启动 gw/node
./scripts/run_web.sh --build           # 启动后端 + Vite Board
```

`run_live.sh` 会把生成的 `gw.toml`/`node.toml` 写到 `run/live/`，不会覆盖
`config/`。CTP 账号只从本机 env 文件或环境变量读取。

### 4.4 远端 node

在 node 机器上至少修改：

```toml
[serve]
bind = "0.0.0.0"        # 仅监听本机时保持 127.0.0.1
port = 18081

[serve.auth]
enabled = true
token_env = "TQSDK_SERVE_TOKEN"
allow_query_token = true     # 浏览器 WebSocket 不能设置 Authorization
exempt_healthz = true
allowed_origins = [
  "http://127.0.0.1:5173",
  "http://board-host:5173",
  "https://board.example.com",
  "tauri://localhost",
  "http://tauri.localhost",
]
```

启动前设置 token：

```bash
export TQSDK_SERVE_TOKEN='长随机字符串'
./build-ui/tqsdk-node -c config
```

Board 侧三种连法：

1. **桌面 UI**：顶栏「节点」→ 远端 node → 填 `http://node-host:18081` 和 token
   → 保存并重载。桌面会把配置写入 `connection.json`，下次启动不再拉本地 sidecar。
2. **桌面环境变量**（适合自动化/无 sidecar 机器）：

   ```bash
   TQSDK_NODE_URL=http://node-host:18081 \
   TQSDK_NODE_TOKEN='<token>' \
   /opt/tqsdk-board/bin/tqsdk-board
   ```

3. **浏览器 + 反代**：用 Caddy/nginx 把 `/api` 反代到 node；浏览器只访问同源地址，
   不直接跨机请求 node。配置文件见 `deploy/caddy/Caddyfile` 和
   `deploy/nginx/tqsdk.conf`。

浏览器直接跨机访问 node 时必须让 `allowed_origins` 包含浏览器的准确 origin。
不要用通配符。

### 4.5 配置速查

| 想改什么 | 文件/入口 |
|---|---|
| gw 用哪个 IPC 组 | `config/gw.toml` 的 `[gateway].ipc` |
| gw 行情/交易类型 | `[md].kind`、`[td].kind`，叶子在 `shared/*.toml` |
| node 监听/端口 | `config/node.toml` 的 `[serve]` |
| node HTTP 鉴权/CORS | `[serve.auth]` |
| WS 队列/心跳 | `[serve.ws]` |
| 账户/IPC 对应 | `[[accounts]]` + `[ipc.<key>]` |
| 合约目录/缓存 | `shared/cache.toml`，或 node 内 `[cache]` |
| Board 的 node 地址 | UI「节点」；`VITE_PROXY_TARGET`（开发）；`TQSDK_NODE_URL`（桌面） |
| 桌面本地配置目录 | `TQSDK_DESKTOP_CONFIG_DIR`（含 `gw.toml`/`node.toml`） |

## 5. 启动 Board

### 5.1 浏览器开发模式

```bash
# node 默认 18081
pnpm --dir board dev

# 其他 node
VITE_PROXY_TARGET=http://127.0.0.1:18082 pnpm --dir board dev
```

打开 <http://127.0.0.1:5173>。开发服务器把 `/api/*` 和 `/api/stream` 代理到
node；Vite 代理配置在 `board/apps/web/vite.config.ts`。

### 5.2 浏览器生产模式

```bash
VITE_API_BASE=/api pnpm --dir board build
# 将 board/apps/web/dist 放到 nginx/Caddy，/api 反代到 node
```

### 5.3 桌面

```bash
pnpm --dir board desktop:dev
# 或先打包
./scripts/package_desktop.sh --build-dir build-ui
```

桌面默认启动本地 sidecar（SimTd 配置），token 随机生成，不写配置文件。
如要连接远端 node，用第 4.4 节的 UI / 环境变量。

### 5.4 已安装包

服务器包安装后：

```text
/opt/tqsdk-cpp/bin/tqsdk-gw
/opt/tqsdk-cpp/bin/tqsdk-node
/opt/tqsdk-cpp/lib/*.so
/opt/tqsdk-cpp/include/...
/opt/tqsdk-cpp/share/doc/tqsdk/...
/opt/tqsdk-board/web/...          # 生产静态前端
/opt/tqsdk-board/docs/...         # Board 文档
/etc/tqsdk/gw.toml
/etc/tqsdk/node.toml
/etc/tqsdk/tqsdk.env
```

```bash
sudoedit /etc/tqsdk/gw.toml /etc/tqsdk/node.toml
sudo chmod 600 /etc/tqsdk/tqsdk.env
sudo systemctl enable --now tqsdk.target
systemctl status tqsdk-gw tqsdk-node
curl -s http://127.0.0.1:18081/readyz
```

桌面包安装后：

```text
/opt/tqsdk-board/bin/tqsdk-board
/opt/tqsdk-board/lib/tqsdk-board/resources/...
/usr/bin/tqsdk-board -> /opt/tqsdk-board/bin/tqsdk-board
/usr/share/applications/tqsdk-board.desktop
```

AppImage 不需要安装，直接运行：

```bash
chmod +x tqsdk-board-<version>-x86_64.AppImage
./tqsdk-board-<version>-x86_64.AppImage
```

无 FUSE 的开发机/容器使用 `--appimage-extract-and-run`。

## 6. 测试与诊断

```bash
# C++ 全量
ctest --test-dir build-ui --output-on-failure -j $(nproc)

# Board
pnpm --dir board typecheck
pnpm --dir board test
pnpm --dir board build

# 真实 node + 浏览器 UI 验收
TQSDK_NODE_URL=http://127.0.0.1:18081 ./scripts/web_ui_acceptance.sh

# 一键本地 CI
./scripts/ci_local.sh
```

常见问题：

- **18081 不通**：`config/node.toml` 的 `[serve].port` 和 `TQSDK_WEB_PORT`/
  `VITE_PROXY_TARGET` 是否一致；
- **Board 显示 READONLY**：node `/readyz` 未 ready，或 WS 未连上；
- **桌面 white screen**：看应用数据目录 `bootstrap-error.txt` 和
  `desktop-diagnostics.log`；
- **远端 REST 401**：`TQSDK_SERVE_TOKEN` 和 UI 填的 token 不一致；
- **远端浏览器 CORS 失败**：把准确 origin 加入 `[serve.auth].allowed_origins`；
- **远端 WS 401**：需要 `allow_query_token = true`（Board 的 WS 用 query token）。
