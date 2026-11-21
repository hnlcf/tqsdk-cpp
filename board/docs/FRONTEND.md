# TQSDK Board Web 前端

> 状态：当前唯一前端；Qt UI 代码已删除。
> 目录：`board/apps/web/`；包名：`tqsdk-board`。数据路径见 [DATA_FLOW.md](DATA_FLOW.md)。

## 1. 技术栈

```text
SolidJS + TypeScript + Vite
pnpm（package manager）
TradingView Lightweight Charts v5（Apache-2.0）
node REST + WebSocket（/stream）
```

Node 使用 `nvm.fish` 或 nvm：

```bash
pnpm --dir board install
pnpm --dir board dev
```

默认 Vite 代理 `/api` 到 `http://127.0.0.1:18081`；连接其他 node：

```bash
VITE_PROXY_TARGET=http://127.0.0.1:18082 pnpm --dir board dev
```

顶栏「节点」可以在运行时切换本地/远端 node。桌面端保存后会写入
`connection.json` 并重启 sidecar/远端运行时；浏览器端保存到 localStorage。

## 2. 连接配置

| 场景 | 入口 |
|---|---|
| 浏览器 + Vite 开发代理 | `VITE_PROXY_TARGET=http://node:18081 pnpm --dir board dev` |
| 浏览器 + 生产反代 | `VITE_API_BASE=/api` 构建，nginx/Caddy 将 `/api` 反代到 node |
| 浏览器直连远端 node | 顶栏「节点」→ 远端；node 必须允许当前 origin |
| 桌面 + 本地 sidecar | 默认；Tauri 启动 gw/node 并注入随机 token |
| 桌面 + 远端 node | 顶栏「节点」、`TQSDK_NODE_URL`/`TQSDK_NODE_TOKEN` 或 `connection.json` |

桌面远端模式不会启动本地 sidecar。REST 仍经 Rust bridge，WebSocket 直连远端
node；bridge 只接受当前注册的 node origin。配置字段和时序图见
[DATA_FLOW.md](DATA_FLOW.md)。

## 3. 字体、高 DPI 与显示

- 拉丁字体使用随包分发的 Roboto（400/500/700，WOFF2，Apache-2.0）；
- 中文使用 SimSun 子集（GB2312 + 当前界面文案，WOFF2）；文件缺失时回退到
  Noto Sans CJK SC，不会出现空白；
- 基础字号 16px，常见表格/工具栏标签按 1.1 倍调整；行高 1.5；
- 显式设置 `-webkit-text-size-adjust: 100%`，避免 WebKit 自动放大造成行高断裂；
- Tauri 窗口默认 `set_zoom(1.05)` 并允许 Ctrl+`+`/`Ctrl+-`/`Ctrl+0` 调整；
- 桌面高度 ≥780px 时终端锁定为 `100dvh`，顶栏、图表、持仓表和页脚保持可见；
  右侧下单/盘口/成交栏独立纵向滚动，短窗口不再把盘口或成交明细裁掉；
- Tauri 最小窗口为 1280×800，默认 1600×960；窗口更小时回退为整页滚动；
- 图表工具栏在窄宽度下换行，按钮文字不逐字竖排；
- 字体生成：`TQSDK_SIMSUN_SOURCE=/path/to/simsun.ttc ./board/scripts/prepare-fonts.sh`；
- SimSun 是专有字体，公开发布前必须确认授权。来源与许可证见
  [../apps/web/public/fonts/README.md](../apps/web/public/fonts/README.md)。

## 4. 页面与功能

### 下单板

- 买开/卖开/平多（SELL CLOSE）/平空（BUY CLOSE）；
- 平仓按钮显示可平数量，无对应仓位时禁用；
- SHFE/INE/GFEX 的平今/平昨由 CTP 网关按当前持仓自动选择。

### 自定义指标

- 指标统一为 WASM 插件 + Worker + Manifest；MA/BOLL/MACD/RSI 已迁移；
- Wasm 只读历史 OHLCV，不提供 host imports/网络/DOM；
- 支持 line/histogram/area/band/markers 和副图；
- 默认启用 EMA 多均线（默认 6 条）和 MACD；其他插件在浮动列表中启用；
- 指标设置中可修改 manifest 参数，并显示插件版本；
- 指标启用状态、参数、输出颜色/线型/显隐、动态均线增删自动保存在浏览器 localStorage；
- 自选列表宽度、右侧栏宽度和持仓表高度可拖动，并保存到 localStorage；
- 详细方案见 [INDICATORS.md](INDICATORS.md)。

### 交易终端

- 自选列表：多列表、新建/重命名/删除、代码/名称模糊搜索、上下移动、localStorage；
- K 线：1m/5m/15m/30m/1h/2h/4h/1d/3d/1w；
- 分时：当前 China futures session、面积图、均价线、成交量、昨收；
- 指标：MA/BOLL/MACD/RSI；
- 盘口：5 档深度，点击价格填入下单板；
- 分笔成交：由 quote volume 增量生成；
- 三键下单：买开/卖开/平仓直接提交；价格类型支持限价/对价/市价/五档价；
  指令支持普通/FAK/FOK，数量条件支持 ANY/MIN 与最小成交手数；
  后端映射 IOC+ANY/ALL/MIN 并保留 advanced 审计字段；
- 持仓/委托/成交：REST + WS 合并；持仓多空合并为一行，
  显示合约名、最新价、开仓均价、保证金、浮动盈亏、浮盈比例、持仓市值、资金占比；
- 持仓实时性：quote 更新时前端重算浮动盈亏/市值，交易快照 5s 兜底对账；
- 账户权益：权益/可用/保证金/浮盈/风险度；权益按实时持仓浮盈修正，
  WS 快照与 5s REST 对账同步；
- `/readyz` 或 WS 未就绪时禁用报单；
- 下单板提供“保证金预检”，显示保证金、手续费和最大可开手数；
- 持仓表提供反手/移仓操作，表格工具栏提供全撤和一键平仓；
- 持仓/委托/成交表使用固定行高的窗口化渲染，只挂载可视区附近的行；
- 下单板支持 Alt+B（买开）、Alt+S（卖开）、Alt+1–4（快捷指令）和 Alt+Q（预检）；
- 持仓列可显示/隐藏、调整宽度和上下移动，配置保存在 localStorage；
- 默认专业紧凑密度，顶栏可切换标准/紧凑；
- 顶栏提供 1×1 / 2×2 / 2×4 多图网格，图表格可切换合约；
- 网格使用同一周期，并支持十字光标联动；
- 顶栏提供标准/研究/交易/紧凑布局模板，图表工具栏提供“新窗口”；
- 盘口点击价位会带入下单板并显示买卖方向提示；
- 期权 T 型报价采用 Call/Put 双栏、行权价居中、涨跌热力背景和虚拟行。

### 期货列表

目录搜索、交易所筛选、可见行 quote 订阅、点击进入终端。
目录不可用时显示明确 MOCK/错误状态，不伪装成实盘。

### 期权链

产品/合约/到期选择、T 型报价、组合到期损益、期权与标的 K 线；
ATM 行权价由后端模型驱动；工具栏可切换欧式 BS/美式 CRR 和步数；
「波动率曲面」视图显示多到期日/多执行价的理论价、IV 和 Greeks。
当前只覆盖分析和曲面，CTP 行权/询价/组合保证金尚未接通；这部分不会用本地模拟冒充真实柜面能力。

### 多账户与图表稳定性

- 顶栏账户选择器从 `/accounts` 加载；切换账户时行情流重连到
  `/stream?account=<id>`，每个账户使用独立 WebSocket hub；
- 持仓/委托/成交同时保留 REST `?account=` 首次快照，WS snapshot/diff 负责后续
  增量；交易 topics 总是按当前账户订阅；
- WASM 输出按 chart+bars+参数缓存，颜色/线型/显隐变化不重跑数值计算；
- 持仓表使用稳定列宽和 tabular numbers，实时价格变化不会推动列宽；
- K 线切换合约/周期时只做一次适配缩放，实时更新保留用户缩放；
- K 线时间轴/十字光标按 China wall-clock 显示（UTC+8），不依赖浏览器时区。

### 运维

顶部「运维」入口（`?view=ops`）每 3 秒刷新，并显示跨账户组合权益/持仓：

- `/readyz` 的 md/td/phase/expected_disconnect；
- `/accounts` 多账户列表、默认账户、余额/可用/保证金/风险度；
- `/tick-cache/status` 的 accepted/written/pending/dropped；
- `/kline-cache/status` 的写入状态和文件路径；
- `/metrics` 的 gw 进程快照（pid、uptime、auth、md 重连/错误）；
- 常用 REST 端点速查。

Playwright 包含四组暗色视觉基线：

```text
e2e/visual.spec.ts         运维页
e2e/visual-views.spec.ts   交易终端 / 期货列表 / 期权链
```

基线位于对应的 `*-snapshots/` 目录；测试使用固定 API 数据和固定时钟，
动态账户、状态栏、更新时间等区域在截图时 mask，避免把实时余额/时间写进基线。

## 5. 数据流（详细图见 [DATA_FLOW.md](DATA_FLOW.md)）

```text
node REST /quote /kline /trading-snapshot /catalog
        │
        ├─ 初始快照
        ▼
SolidJS App state
        ▲
        │
node WS /stream snapshot/diff
        │  topics: account/orders/trades/positions
        │  klines: symbol + duration_ns
        │
        ▼
自选/图表/盘口/买卖/持仓/委托/成交/权益
```

关键约束：

- WebSocket 订阅必须显式发送交易 topics；缺省只推行情；
- 断线指数退避重连，重连后重新订阅并依赖服务端 snapshot 恢复；
- Topbar 明确显示连接中/自动重连中状态；
- 可通过 `VITE_WS_ENCODING=msgpack` 使用 binary MessagePack 流；
- K 线历史 REST + WS 增量合并，图表使用命令式 `series.update()`；
- 行情进入 Solid signals，但图表实例不随每个 tick 重建；
- REST 快照与 WS snapshot 合并，交易数据不使用 mock 冒充；
- 分时 session 固定使用 China Standard Time，不依赖浏览器时区。

## 6. 指标配置

- 指标设置弹层支持 MA 周期/颜色、BOLL 周期/倍数/颜色、
  MACD 快慢信号/颜色、RSI 周期/颜色；
- 配置写入 `localStorage`，并保留旧 v1 配置迁移；
- WASM 自定义指标路线和兼容边界见 [INDICATORS.md](INDICATORS.md)。

### 本地持久化

WebUI 使用 `localStorage`，不是 cookie，也不会把指标配置发往后端：

```text
tqsdk.wasm.indicators.v1   指标启用/参数/输出样式/动态均线
tqsdk.workspace.layout.v1  左侧宽度/右侧宽度/持仓表高度
tqsdk.theme                主题
tqsdk.watchlists.v2        自选列表
```

这些数据按浏览器 + origin 隔离；清理浏览器站点数据会恢复默认。指标参数不包含
账户、密码或 token。

## 7. K 线与 TradingView

当前使用 **Lightweight Charts**：

- Apache-2.0，自托管，TradingView 风格；
- 蜡烛/面积/柱状/线、十字光标、缩放、panes、primitive；
- 指标由 WASM 插件计算，再添加为 series；
- 已内置 EMA/MA/BOLL/MACD/RSI/ATR/Donchian/KDJ/CCI/OBV/VWAP；
- 已实现基础水平线/趋势线（localStorage 按 symbol|period 持久化）；
- 斐波那契/自由画线/编辑手柄仍需要 primitive/overlay；

TradingView **Advanced Charts / Charting Library** 提供完整指标和画线，但
是专有许可，不是开源依赖。若需要这些能力，应单独评估许可，不应默认打包。

## 8. 代码结构

```text
board/apps/web/src/
  api/client.ts            REST/WS、重连、订阅 release
  hooks/useWorkspaceLayout.ts  布局拖动 + localStorage
  hooks/useWasmIndicators.ts   WASM 生命周期 + 计算缓存
  hooks/useMarketStream.ts     WS 账户连接/重连
  hooks/useChartData.ts        K 线 REST + live bar 合并
  hooks/useTradingSession.ts   账户/持仓/委托/成交/下单
  chart/data.ts                OHLCV 转换 + bar 合并纯函数
  chart/seriesMapping.ts       纯 candle/line/volume 映射
  chart/drawings.ts            画线类型/校验/序列点
  chart/KLineChart.tsx         K线 + WASM 指标 + panes + 画线
  chart/IntradayChart.tsx      分时
  chart/theme.ts               图表主题
  indicators/indicators.ts     分时/session 工具（旧指标计算已删除）
  components/                  自选/下单/盘口/分笔/交易表/顶栏
  pages/                       期货/期权
  lib/                         storage/format/trade merge
  styles/global.css
```

## 9. 测试

```bash
pnpm --dir board test
pnpm --dir board typecheck
pnpm --dir board build
```

当前 Vitest 覆盖（45 项，含 WebSocket 行情合并、虚拟窗口和列配置）；Playwright E2E（13 项）：

- 自选搜索 `SHFE.ao2701` 后大小写不变；
- 通过 1m/5m 周期切换、分时切换、图表缩放；
- 水平线/趋势线绘制、清除和刷新持久化；
- 账户选择器可见；
- 指标设置是浮动列表，点击插件进入详情；输出可单独配置显示、颜色、线型和线宽；
- EMA/MA 支持最多 8 个周期槽位的添加/移除。
- 默认输出图例包含 EMA5/10/20/60/120/200 和 MACD DIF/DEA/HIST；
- 启用 MA 后出现 MA5；关闭 MACD DIF 后对应输出消失；
- 刷新后指标参数/输出配置/启用状态保留；
- 拖动左侧 panel 后刷新，宽度保持；
- 1440×900 与 devicePixelRatio=1.5 下页面不产生横向/纵向整页溢出，右侧栏可滚动到盘口和成交明细；
- Roboto 与 TQ SimSun 均通过 `document.fonts.check` 实际加载；
- 分时 session、bar 合并、series 映射、layout、trade diff、画线序列有纯函数单测；
- WS 账户作用域、重连退避和重新订阅有 fake WebSocket 单测；
- KQ 主连 1d 原始/前复权/后复权 API 参数和 UI 选择已覆盖。

Vitest 覆盖：

- SMA/EMA/BOLL/MACD/RSI；
- China futures session 分时选择；
- China time 标签与 K 线 tick mark；
- 合约名/乘数/本地模糊搜索 fallback。

真实行情/下单验证需要 node 和网关；浏览器截图只能证明界面/渲染，不等于
CTP 验收。

## 10. 后续

- 高级画线（Fibonacci/自由画线/编辑手柄）；
- 指标 Worker/增量计算（已有全量 profile，0.65ms/11 插件）；
- 期权希腊字母/波动率（已实现美式/IV 曲面，后续补行权/询价）；
- WebSocket 压缩或二进制行情；
- 前端端到端 Playwright 测试（含期权曲面和交易运维动作）。

## 实时流背压与慢消费者

`/stream` 每个连接有独立有界发送队列，服务端不会让一个不读取 socket 的浏览器
无限占用内存：

- `max_queue`：待发送消息数上限；
- `max_queue_bytes`：待发送字节上限，默认 16 MiB；
- `slow_consumer_close_after`：累计丢弃消息达到阈值后主动断开连接，客户端会自动
  重连并重新取 snapshot，避免在丢失增量后继续展示不一致状态；
- 队列满时优先丢弃最旧消息；短时突发不会立即断连；
- 编码在客户端 strand 执行，不阻塞 hub/core 的行情广播。

`/metrics` 的 `ws` 节点包含 `clients`、`queued_messages`、`queued_bytes`、
`peak_queue_bytes`、`dropped_total`、`slow_disconnects` 等字段，可用于确认是否
需要调整窗口或定位慢客户端。


### 实时行情模拟回归

`board/apps/web/e2e/live-sim.spec.ts` 使用脚本化 WebSocket 持续推送欢迎帧、快照和 quote/kline diff，
不依赖真实柜台，模拟用户以下操作：

- 实时价格刷新；
- 1m/5m/分时切换；
- 保证金预检；
- 持仓反手弹窗；
- 页面错误检查。

运行：

```bash
pnpm --dir board exec playwright test e2e/live-sim.spec.ts
```

Playwright 会生成 `video.webm`；本轮演示视频保存在：

```text
artifacts/web_ui_demo.webm
artifacts/web_ui_frames/
```

该模拟用于验证 UI 的显示和交互，不等同于 CTP/实盘验收。


## 实时节点 UI 验收

真实节点（不注入 mock）可运行：

```bash
./scripts/web_ui_acceptance.sh
```

脚本会启动一个指向现有 node 的 Vite，使用 Chromium 驱动真实页面，检查：

- `/readyz` 就绪；
- 交易终端 workspace/account 选择器可见；
- 布局模板和列设置可操作；
- 页面无未捕获异常；
- 保存截图、视频和 `result.json`。

周期性验收：

```bash
./scripts/web_ui_acceptance_loop.sh --duration-sec 86400 --interval-sec 900
```

2026-11-20 对本地 CTP/TQ node 的一次验收已看到实盘账户、持仓、盘口和 K 线，
且使用当前 node build 时没有失败响应；当时 TD 处于 settlement，
`/readyz` 按设计返回 503、`tradingReady=false`，只读 UI smoke 通过，
真实报单/成交仍需交易时段验收。产物目录：

```text
artifacts/web_ui_live_20261120_184617/
```

## 仍未完成

- CTP 期权行权、询价和组合保证金：需要 CTP 专用报单/询价 API 和回报，不是普通 InsertOrder；
- 真实 CTP 长时间 UI 验收：脚本已具备，但还需跨交易日持续运行并人工核对报单/撤单/成交；
- 快捷键目前覆盖下单板，以及 Alt+D（密度）、Alt+F（专注图表）、Alt+G（切换网格）。


## 11. 性能与组件边界

- `createMarketStream()` 将 quote diff 按 animation frame 合并；
- `mergeTradeData()` 对“只包含行情键”的 snapshot 保留上一份交易实体，
  避免行情快照把持仓/委托清空；
- `useTradingSession()` 在 WS 在线时不再用较旧的 REST snapshot 覆盖实时交易状态；
- 持仓/委托/成交使用 `virtualWindow()` 固定行高窗口化；
- `TradingTables` 已拆出 `TradingOperationDialog` 和
  `PositionColumnSettings`，交易操作/列设置的状态不再阻塞表格热路径；
- 期权曲面只在打开对应 tab 时请求；
- 期权链和持仓/委托/成交表都使用虚拟行；
- 默认进入专业紧凑模式，减少首屏空白和无效卡片。


## 12. Q7 对齐清单

已按 `artifacts/reference/q73.mp4` 对照实现：

- 默认专业紧凑密度，表格/工具栏/侧栏整体压缩；
- 顶栏 1×1、2×2、2×4 图表网格；
- 网格每格独立合约、统一周期、十字光标联动；
- 专注图表模式隐藏侧栏和交易表；
- 盘口价位带入下单板，并显示买入/卖出方向提示；
- 期权 T 型报价 Call/Put 双栏、行权价居中、涨跌热力背景；
- 期权链、持仓、委托、成交虚拟滚动；
- Alt+D / Alt+F / Alt+G 工作区快捷键。

尚未覆盖：Q7 的完整多窗口 MDI、任意面板停靠/拆分、期权行权/询价。
