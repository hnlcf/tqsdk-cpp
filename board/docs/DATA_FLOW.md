# TQSDK Board 数据交互

本文回答一个容易混淆的问题：**前端到底是不是通过 Rust 转发访问 node？**

答案是：**REST 在桌面端经过 Rust bridge，WebSocket 始终直连 node。**
浏览器模式两者都不经过 Rust。三种部署方式的数据路径如下。

## 1. 浏览器 + 本地 node

开发环境：

```text
浏览器 (http://127.0.0.1:5173)
  │  REST  /api/*
  ▼
Vite dev proxy
  │  去掉 /api 前缀
  ▼
tqsdk-node (http://127.0.0.1:18081)
  ▲
  │  WebSocket /api/stream -> ws://127.0.0.1:18081/stream
  └────────────── 直连（Vite 代理 WS upgrade）
```

生产环境用 nginx/Caddy 替代 Vite，路径约束相同：`/api/` 反向代理到
node，`/api/stream` 必须保留 `Upgrade`/`Connection` 头。TQSDK Board 的
`VITE_API_BASE` 默认是 `/api`。

```text
浏览器
  │  同源 /api/* + /api/stream
  ▼
Caddy / nginx ───────────────► tqsdk-node
```

## 2. 桌面端 + 本地 sidecar

```text
Tauri (WebKitGTK)
  │
  ├─ REST fetch(`${api_base}/accounts`)
  │    │  window.fetch monkey-patch
  │    ▼
  │  Rust command desktop_http
  │    │  allowlist: loopback + 当前注册的 node origin
  │    │  Authorization: Bearer <随机 token>
  │    ▼
  │  tqsdk-node (127.0.0.1:随机端口)
  │
  └─ WebSocket `ws://127.0.0.1:<port>/stream`
       └──────────────────────────────► tqsdk-node
```

- Rust supervisor 启动 `tqsdk-gw` + `tqsdk-node`，生成 32 字节随机 token；
- `BootstrapResponse { mode, api_base, token, runtime }` 通过初始化脚本注入；
- REST 走 `desktop_http` 的原因：WebKitGTK 对 dev origin / tauri origin 到
  随机 loopback 端口的跨源请求有额外限制；由原生进程发请求最稳定；
- WebSocket 是浏览器原生跨源能力，**不经过** Rust，延迟路径更短；
- node 的 `[serve.auth].allowed_origins` 必须包含 `tauri://localhost`
  和 `http://tauri.localhost`（桌面）或实际 Web origin（浏览器）。

桌面端为每次启动生成新 token，因此不需要把 token 写入配置文件。

## 3. 桌面端 + 远端 node

```text
本机 TQSDK Board                       远端机器
┌──────────────────────────┐          ┌──────────────────────┐
│ Tauri + WebView           │          │ tqsdk-gw             │
│  ├ REST -> Rust bridge ───┼── HTTP ─►│   │ IPC              │
│  └ WebSocket ─────────────┼── WS ───►│ tqsdk-node           │
└──────────────────────────┘          └──────────────────────┘
```

配置入口（优先级从高到低）：

1. 环境变量 `TQSDK_NODE_URL` + `TQSDK_NODE_TOKEN`；
2. `connection.json`（`TQSDK_DESKTOP_CONNECTION_FILE` 可覆盖路径）；
3. UI 顶栏「节点」设置：保存到 WebView `localStorage`，并写入桌面
   `connection.json`，下次启动直接进入远端模式。

`connection.json` 示例：

```json
{
  "mode": "remote",
  "api_base": "http://192.168.1.20:18081",
  "token_env": "TQSDK_REMOTE_TOKEN"
}
```

也可以直接写 `"token": "..."`，但更推荐用 `token_env`，避免把 token 落盘。

远端模式下 Rust **不会启动本地 gw/node**。REST bridge 只允许当前注册的
node origin，防止 WebView 被利用后变成任意 SSRF；WebSocket 仍由 WebView 直连
远端 node。

远端 node 必须：

- 监听可被本机访问的地址（不要只 bind `127.0.0.1`）；
- 配置 auth token，并允许 Board 的 origin；
- 放行 `/stream` 的 WebSocket upgrade；
- 防火墙放行对应端口。

## 4. REST 与 WS 的分工

| 数据 | REST 初始快照 | WS 增量 |
|---|---|---|
| 合约目录 | `GET /instruments`、`GET /catalog/status` | 无（周期刷新） |
| 行情 | `GET /quote?symbols=...` | `quote` diff |
| K 线 | `GET /kline?symbol=&duration_ns=` | `kline` diff |
| 账户 | `GET /accounts`、`GET /trading-snapshot` | `account` snapshot/diff |
| 持仓 | `GET /positions` | `positions` snapshot/diff |
| 委托 | `GET /orders` | `orders` snapshot/diff |
| 成交 | `GET /trades` | `trades` snapshot/diff |
| 就绪状态 | `GET /readyz`、`/healthz` | 重连状态由 WS 事件驱动 |
| 运维 | `/metrics`、缓存状态 | 无 |

WebSocket 订阅必须显式发送 `subscribe`，交易 topics 为
`account`、`orders`、`trades`、`positions`；缺省只推行情。断线采用指数退避
重连，重连后重新订阅，以服务端 snapshot 覆盖本地状态，再用 diff 追赶。

`quotes` diff 只包含变化字段（以及目录静态字段），不是完整 quote。前端以
symbol 为单位做字段级合并：未出现的键保留上次值，显式 `null` 也保留最近
有效值。只有交易实体（orders/trades/positions）才按 id/symbol 做对象级 upsert。

## 5. 关键边界

- 前端不链接 `tqsdk_core`，只认 REST/WS；
- REST token 使用 `Authorization: Bearer`；浏览器 WebSocket 无法设置 header，
  当前客户端把 token 放入 query，因此 node 必须 `allow_query_token = true`，
  反向代理日志应脱敏该参数；
- Rust bridge 有请求体 8 MiB、响应体 32 MiB 上限，拒绝凭据 URL 和重定向；
- 桌面端 UI 切换节点后会重载页面，避免一个页面混用两个 node 的账户/行情；
- node、gw、Board 可分别部署在不同机器；Board 只依赖 node 的 HTTP/WS 地址。
