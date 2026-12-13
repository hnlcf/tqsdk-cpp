# Roadmap

本文只列当前仍需要推进的工作。历史路线和已删除方案用 Git 历史追溯。

## 1. 当前基线

已具备：

- Tq 行情 / CTP 真实交易 / Sim 交易；
- `tqsdk-gw` + `tqsdk-node` 两进程、IPC seq/replay；
- REST/WS 数据面、多账户路由、账户级 task/risk；
- TQSDK Board（`board/` 单工作区：SolidJS Web + Tauri 桌面壳 + WASM 扩展）；
- Board 可通过顶栏「节点」/环境变量/`connection.json` 连接远端 node；
- Roboto + SimSun 子集、HiDPI、终端锁视口；右侧三块卡片填满可用高度并可分别拖动；
- 服务端与 Board 采用 `/opt/tqsdk-cpp`、`/opt/tqsdk-board` 双目录安装；
- WASM 指标、K 线缓存、合约目录、节假日、连续合约；
- C++ BacktestEngine、Python `tqsdk_py`、实盘策略适配器；
- 高级报单、TargetPosTask/InsertOrderTask、RiskManager；
- 认证/审计/systemd/TLS 部署模板、DEB/RPM/TGZ/容器、桌面 DEB/RPM/AppImage；
- TQ OTG 全部 aid 的结构化消息与 TqTdGateway；
- error handling 已统一到 `std::expected` / noexcept 边界；
- 原生客户端多账户/账户组过滤、CTP 结算单归档/PDF、银期转账限额、
  策略 Shadow/Sim/Live 执行与 journal 去重、期权列设置、全局搜索命令、
  静态图层缓存、10k 行真实 Avalonia AOT 滚动和混合 DPR 基线
  （真实 CTP 仍需可用前置/银行权限验收）。

## 2. 当前优先级

1. **TQ TD 真实交易验收**：交易时段完成 TqTdGateway 登录后的 account/positions
   截面、报单、撤单、成交回报和断线恢复；只读握手已通过，真实报单待执行。
2. **CTP 连续交易日验证**：`scripts/ctp_week_supervised.sh` 新启动 7 天 soak
   （`artifacts/ctp_week_045/`），完成跨结算日 session、每日对账和
   平今/平昨矩阵前不宣称通过；旧 `ctp_week_043` 只运行约 2.5 天，仅保留作诊断。
3. **Windows CTP**：编译、SDK 打包和 SimNow 验证。
4. **性能/协议**：WS binary/MessagePack 已有 opt-in 实现；WS 队列字节上限、
   慢消费者断开策略和 `/metrics.ws` 已完成；虚拟列表和 IPC 共享内存仍按
   profile 结果决定是否推进。

## 3. 已完成的重点能力

- TQ 协议消息层与 TqTdGateway：`req_login`、`confirm_settlement`、
  `peek_message`、order/cancel、trade diff/snapshot、重连；
- WebSocket 多账户过滤、账户级 task/risk；
- 多账户 TqApi/回测、Tick/DataSeries/期权分析；
- WASM 指标插件和 Worker 沙箱；
- 生产化入口：token 认证、日志脱敏、JSONL 审计、systemd、TLS 反向代理模板；
- K 线左拖历史分页：SQLite `load_before` → `md_history` IPC → TQ 独立历史窗口，
  主图/网格自动续页并保持可视区；原始价支持跨页，复权首屏保留；
- Board 回归：Vitest 101、Playwright 15（含账户切换、断线、视觉基线、HiDPI/字体、
  窄窗口工具栏、布局菜单、右栏/交易面板拖动持久化、T 型报价逐行对齐、
  算法下单弹窗、期权联动、左拖历史分页、稀疏行情合并、K 线 pane/图例拖动、
  三张交易表排序/排序持久化与固定行高、持仓线标签稳定 DOM、下单提示音/顶部气泡）；
- GitHub Actions cpp/board/python 三个 job 与本地 sanitizer 回归。

## 4. 验收定义

每项完成必须同时满足：

1. 代码边界清晰，依赖方向不逆转；
2. 单元/集成/e2e 回归通过；
3. 关键失败路径有测试或可重复脚本；
4. canonical docs 同步更新；
5. 不把预期断线/撮合限制伪装成 PASS。
