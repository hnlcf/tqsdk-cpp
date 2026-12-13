# TQSDK 0.5.0 Release Notes（原生客户端 / 交易闭环）

> 状态：**正式发布**。源码、NativeAOT bundle、RPM/TGZ 与 clean Release CTest
> 已在本机验证；DEB/RPM/TGZ/桌面包等最终附件由 `v0.5.0` tag 的 GitHub Actions
> release workflow 构建。真实 CTP/SimNow/TQ 柜台验收仍以可用前置和交易时段为准，
> 本文不把未执行的验收写成 PASS。
>
> 注意：v0.5.0 查看 CTP 结算单时，若正文为 GB18030，可能出现
> `invalid UTF-8 byte`；该问题已在 v0.5.1 修复，请优先使用 0.5.1。

## 主题

这一版的主题是 **Avalonia 原生终端收口**、**策略执行闭环** 和
**多账户运营能力生产化**，同步补齐长稳、AOT 和 WS 重连证据。

## 主要变化

### 1. 原生 Avalonia 前端对齐 Web

- 期权页：T 型报价列顺序/显隐/紧凑行高可配置，CALL/PUT 镜像，
  `选项设置 → 列设置` 持久化到 `options-page.json`（schema v3）；旧
  `showGreeks=false` 状态自动迁移为隐藏 Vega/Theta/Gamma/Delta。
- 账户汇总：按险种/账户组过滤，净敞口标题与合计随分组变化；账户组
  来自本地 vault，未配置时回退“默认”。
- 策略工作台：用户侧只保留“回测 / 实盘”两个模式；回测使用本地模拟账户，
  初始资金可改（默认 10,000,000），日历 + 24 小时时间滚轮选择起止，到最新
  数据/区间末尾自动停止并生成收益、年化、回撤、夏普、胜率、盈亏比等汇总；
  实盘从 vault 选择 CTP 直连/TQ TD 账户，启动后手动停止，账户每日
  08:30/20:30 自动重连。回测按极速/快速/标准/慢速逐根回放，K 线/成交/日志/
  权益运行中持续刷新；策略页配置（合约、参数、周期、模式/账户、区间、
  初始资金、回放速度）落盘 `strategy-workbench.json` 并在重启后恢复。
  成交/委托改为完整表格，权益图有坐标轴和绝对值/百分比切换。
  回测结束后图表保留完整区间（默认最多 50,000 根），可向左拖动回看起始日；
  运行中仅复制最近 600 根控制刷新开销，成交/委托标记改为二分定位。
- 「组件 → 运行状态」对齐 Web Ops：readyz、网关进程指标、Tick/K 线缓存、
  账户截面和跨账户组合持仓，每 3 秒刷新。
- 全局搜索：除合约目录外新增命令词（账户管理、资金汇总、结算单、
  银期转账、期权、交易页），中英文关键词可直达页面/窗口；合约项仍
  进入交易页图表与下单板。
- 浮动窗口/多显示器：按最大交集工作区 clamp，覆盖副屏在左/上方、
  1.0/1.25/1.5/2.0、仅剩 80px 可见、完全离屏等 8 个坐标用例。
- 交易页、自选、表格列宽/排序/显隐、工作区页面、主题与字体等原有
  持久化继续保留；新增视觉回归截图（账户汇总分组过滤、交易页）。

### 2. 策略执行闭环

- `StrategyExecutionMode { Shadow, Sim, Live }`，逐策略绑定账户；非
  Shadow 必须有 `AccountId`，Live 额外要求 `TQSDK_ALLOW_STRATEGY_LIVE=1`。
- 策略订单经 `IStrategyOrderSink` 路由到 node `/order`，按账户隔离；
  连续/指数合约（`KQ.*`）禁止直接报单，`AllowShort=false` 时目标仓位
  clamp 到 ≥0。
- journal 幂等键 `strategyId|accountId|symbol|timeMs|intentIndex|offset|legIndex`；
  重启后 `Pending` 不重发，重复意图标记 `Duplicate`；`CLOSE/OPEN` 拆分、
  最大仓位 clamp、限价按 `last ± PriceOffsetTicks × tick`。
- 自检扩展：Shadow/Sim 模式、10 根诊断 bar、重启去重、`CancelAllAsync`
  后轮询 node 确认无活动委托。2026-11-29 Sim 结果：
  `bars=510 intents=218 injected=10 firstRun=Submitted restartDuplicates=1
  cancelRequested=true cancelVerified=true`；双账户测试把订单路由到
  `account=b`，`account=a` 订单为空。

### 3. 多账户、结算与转账生产化

- 账户 vault：AES-256-GCM（12B nonce / 16B tag / AAD
  `tqsdk-account-v1|<id>`）；Windows 密钥用 DPAPI（`DPAPI1` 前缀），
  非 Windows 保持本地密钥文件；本地二次授权码 PBKDF2-SHA256 120k。
- 审计：append-only JSONL，`record_detail()` 对嵌套 detail 再做敏感键
  脱敏；`settlement.confirm` 改为按实际结果记录 200/4xx/5xx，不再先写
  200；transfer 审计已覆盖失败原因与幂等重放。
- 转账限额：node `/transfer/limits` 返回单笔/日累计配置，原生转账窗
  展示“限额：单笔 X · 日累计 used/limit”；`TQSDK_TRANSFER_MAX_AMOUNT`
  与 `TQSDK_TRANSFER_DAILY_LIMIT`（0=不限）已有 HTTP 测试。
- 结算单：本地按账户/交易日归档，支持索引、读取和 Skia PDF 导出
  （CJK 字体子集，不引入外部 PDF 依赖）；自动开启的启用账户有
  `_accountAutoStarting` 防重入。
- CTP 账户查询/结算/转账失败在非 CTP 网关上明确 fail-closed（502），
  不伪造成功。
- 修复 CTP 账户服务回调缺失：结算单查询/确认状态、银行/签约账户/流水、
  银行余额与转账结果回调统一在 `install_callbacks()` 安装；此前 CTP 已回应
  但网关丢弃，node 端只能等到 25s 超时。
- node 账户/结算/转账 API 改为按**请求对端**判断 loopback：`bind=0.0.0.0`
  时本机原生客户端可正常调用，非 loopback 无 token 仍返回 403。

### 4. 性能与可靠性

- 2 小时 ReplaySoak：7,196,624 quotes、999.5 quotes/s、帧 p50/p95/p99
  **3.41/4.35/4.83 ms**、RSS **99.8→103.8 MB（+4.04%）**、句柄
  **67→67**，`Ok=true`。
- NativeAOT 真实 Avalonia TableView：10,000 行、12,000 次更新、16ms
  步进滚动 12 秒，帧 p50/p95/p99 **17.26/17.55/17.69 ms**，滚动到
  4,909 行；AOT 反射序列化问题用 `JsonSerializerContext` 源生成修复。
- 混合 DPR 图表基线 1.0/1.25/1.5/2.0：p50
  **2.34/3.58/3.94/5.18 ms**，p95 **9.58/3.79/4.07/5.60 ms**。
- 新增真实本机 WebSocket 集成测试：welcome → 抖动 diff → 服务端断线 →
  指数退避重连 → 第二段 diff，验证 `QuoteBook` 最终值和两次 Online；
  `MarketStreamClient.DisposeAsync` 改为幂等。
- C++ 侧已有 `TqMdReconnect.ReconnectsAfterServerClose` 网络重连测试。

### 5. 测试、CI 与发布

- Native 常规门禁（Release，排除 Performance）：**305/305**。
- AOT 策略回归：2019–2026 日线回测 `bars=1917/fills=666`，监控页签
  `日志 688/688、意图 666/666、成交 666/666、汇总 19/19`；1 分钟区间
  `6555 bars/2577 fills` 时 `日志 2000/2000、意图 2577/2577、成交 2577/2577`；
  连续两次回测、中途停止、周末空区间、50k 触顶提示均通过自检。
- C++ clean Release CTest：**452 项，450 通过，2 项真实 TQ 网络用例按环境跳过**；
  Python ctypes 21 项通过。
- NativeAOT 完整 bundle 发布成功（Desktop 约 66MB）；StrategyHost 已从
  `host/strategy/` 移到 `host/TqSdk.StrategyHost`，与 IndicatorHost 同层，
  resolver 仍兼容旧嵌套布局；无 `TQSDK_STRATEGY_HOST` 的 AOT 回测自检通过。
- 包（本地构建）：`tqsdk-native-0.5.0-1.x86_64.rpm`、
  `tqsdk-native-0.5.0-linux-x86_64.tar.gz`；本机 Fedora 无 `dpkg-deb`，
  DEB 只由 CI release 构建。已修 release workflow 的 `tqsdk-native-*` 通配符
  （deb 文件名是 `tqsdk-native_...` 下划线，旧 glob 会静默漏传）。
- 干净解包验证：tar 与 rpm 分别解包到临时目录后运行 AOT 回测 selftest，
  均为 `ok=true, bars=218, fills=86`，StrategyHost 从包内 `host/` 正确解析。
- 后端 `tqsdk` DEB/RPM 改为自包含，直接包含 `/opt/tqsdk-cpp/lib` 下的
  `libtqsdk_*`/`libthost*`，单包即可运行 gw/node；`tqsdk-libs` 只保留 TGZ，
  避免 libs DEB/RPM 与主包文件冲突。CMake 项目版本同步到 0.5.0，
  共享库 soname 不再停留在 0.4.2。
- 后端 `tqsdk-0.5.0-linux-x86_64.tar.gz` 与 `tqsdk-0.5.0-1.x86_64.rpm`
  已在本机构建；分别解包后 `tqsdk-gw --version` / `tqsdk-node --version`
  均返回 `tqsdk-cpp 0.5.0`。
- 发行包统一从 clean `build-package`（Release、无 sanitizer）构建；确认
  `libtqsdk_base.so.0.5.0` 不依赖 ASAN 运行库。
- 新增 CTP SPI 回调测试（fake SPI）：Trader/Market SPI 的结构体拷贝、
  executor 调度、断线原因、`alive=false` 后丢弃回调。
- 策略/指标插件 fuzz、TIP 协议、账户 vault、结算归档 PDF、期权列状态、
  全局搜索词表、双账户 HTTP/审计等均有单元或集成测试。

## 验证命令

```bash
# C++
cmake --build build --target tqsdk_tests -j
ctest --test-dir build --output-on-failure -j "$(nproc)"

# Native
cd board/native
dotnet test TqSdk.Board.Native.slnx -c Release \
  --filter 'Category!=Performance' --nologo
dotnet format TqSdk.Board.Native.slnx --verify-no-changes

# AOT
cd /home/hnlcf/dev/tqsdk_cpp
./scripts/publish_native_aot.sh linux-x64 /tmp/tq_aot_final5
```

## 已知限制

- 真实 SimNow/TQ 柜台验收未在本轮重新执行；此前端口/前置不可用，
  不把模拟结果冒充真实成交。真实 CTP 连续交易日矩阵、Windows CTP、
  TQ TD 报单仍待交易时段与可用账户。
- 2 小时 ReplaySoak 仍使用合成 JSON 输入；本机 WS 抖动/重连测试已通过，
  但未做公网链路 1,000 quotes/s 长稳。
- 原生端节点地址仍通过 `TQSDK_NODE_URL` 或启动脚本配置，尚未提供 Web 同款
  运行时切换 UI；切换节点需重启客户端。
- 策略回测当前按单个合约生成权益，多合约组合权益尚未实现。
- 当前开发机只有一块物理显示器；多显示器 clamp 为坐标模型验证，
  不代表真实双屏热插拔/截图基线。
- DEB 包未在本机 Fedora 构建；CI release 已纳入 tar/deb/rpm 三格式，
  最终是否成功以对应 GitHub Actions 运行与 release 附件为准。
