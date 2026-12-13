# 客户端多账户、结算单与银期转账（E/F）

> 状态：客户端/网关/node 代码已实现；已修复 CTP 结算/银期查询回调缺失与
> `bind=0.0.0.0` 下本机账户 API 被误拒；真实 CTP 结算/银期转账仍待柜台网络与权限验收。
> 决策日期 2026-11-29；实现更新 2026-11-30。
> 多账户默认逐账户展示，提供“逐账户 / 净敞口”两种视图切换。

## 1. 目标

1. 客户端内新增/编辑/删除期货公司账户（CTP）和 TQ 账户，保存凭据并登录；
2. 多账户同时连接、切换、分组、汇总权益/可用/保证金/浮盈；
3. 登录后查看 CTP 结算单，按交易日归档/导出；
4. 通过 CTP 银期转账接口查询资金/银行、银行→期货、期货→银行、转账流水；
5. 不把不同账户的持仓/资金混在一个 DataManager 中，单账户故障不能拖垮其他账户。

## 2. 账户与凭据

### 客户端 AccountVault

- 账户元数据（名称、期货公司/broker id、账号、front、标签、启用状态）和密文
  保存在本地 JSON；
- 密码、auth code 使用 AES-256-GCM 加密；首版密钥保存在权限 0600 的随机
  密钥文件（目录 0700）。`TQSDK_ACCOUNT_KEY_PATH` 可指定路径；后续可在不改密文
  格式的前提下替换为 Windows DPAPI / Linux Secret Service；
- 凭据不写日志、不进入 URL、不出现在崩溃转储的普通文本字段；
- 删除账户必须二次确认；默认只停用不删除密文，用户明确删除才清除。

### 动态网关

为每个 CTP 账户启动独立 `tqsdk-gw` 子进程：

- 客户端生成仅当前用户可读的配置（0600），随机回环 TCP，密码只存在子进程配置/
  内存中；配置在 gateway 运行期保留以支持 supervisor 自动重启，停止时删除；
- 客户端维护 GatewaySupervisor：启动、健康检查（IPC 握手）、指数退避重启、
  单账户失败隔离、日志按账户分离；
- node 只拿到 IPC 地址，不接收明文密码。node 通过新增账户 API 连接该 gateway。

> 若 node 与客户端不在同一台机器，dynamic gateway 需要改成 node 侧 spawn 或
> 受控远程传输；首版只支持本机 loopback。

## 3. node 动态账户 API

新增：

- `POST /accounts`
  ```json
  {
    "id": "ctp-a",
    "label": "期货公司 A",
    "ipc": {"transport": "tcp", "tcp_host": "127.0.0.1", "tcp_port": 14501}
  }
  ```
  通过 `make_remote_engine_config` + `try_make_tqapi` 创建独立 `TqApi`，
  `MultiAccountManager::add_account`；重复 id 返回 409；主账户不可删除；
- `DELETE /accounts/{id}`：停止该账户 TqApi、清理任务/WS hub，主账户拒绝；
- `GET /accounts` 扩展现有响应，返回账户标签、连接状态、是否主账户；
- 所有动态账户/结算/转账 API 按**请求对端**判断：对端是 loopback 或已启用
  node token 才放行；`[serve].bind=0.0.0.0` 时本机客户端仍可访问，非 loopback
  无 token 返回 403；写审计日志；
- node 重启后由客户端 vault 自动重建 gateway + 重新 POST，不把密码写 node 配置。

## 4. 客户端 UI（E2/E3）

- 账户管理器：新增、编辑、测试连接、登录/登出、分组/标签、删除/停用；
- 顶部 AccountPicker 增加“全部账户”；账户切换保留现有单账户视图；
- 汇总视图：
  - 总权益/可用/保证金/浮盈/手续费；
  - 默认按账户展开持仓/委托/成交；
  - 可切换“净敞口”：同合约多空净额，只作为展示，不改变账户持仓和风控；
  - 每个账户显示连接/登录/就绪状态和最后错误；
- 账户断开时只标记该账户离线，不阻塞其他账户和行情。

## 5. 结算单（F1）

在 CTP gateway / node 增加：

- `ReqQrySettlementInfo`：查询指定交易日结算单文本；
- `ReqQrySettlementInfoConfirm`：查询确认状态；
- `ReqSettlementInfoConfirm`：确认结算单；
- node REST：
  - `GET /settlement?account=&trading_day=`
  - `GET /settlement/confirm-status?account=&trading_day=`
  - `POST /settlement/confirm`
- 客户端按交易日归档（SQLite/文件），支持查看、全文复制、导出文本/PDF；
- 只展示 CTP 返回的监管结算数据，不抓取中国期货市场监控中心网页。

## 6. 银期转账（F2）

CTP 接口：

- `ReqQryTransferBank` 查询可转账银行；
- `ReqQryAccountregister` 查询签约银行账户；
- `ReqQueryBankAccountMoneyByFuture` 查询银行资金（余额在
  `OnRtnQueryBankBalanceByFuture` 返回）；
- `ReqFromBankToFutureByFuture` 银行→期货；
- `ReqFromFutureToBankByFuture` 期货→银行；
- `ReqQryTransferSerial` 查询转账流水。

node REST：`GET /transfer/banks`、`GET /transfer/registration`、
`POST /transfer/balance`（密码不会进入 URL）、`POST /transfer`、
`GET /transfer/serial`；客户端所有转账必须：

- 展示账户、方向、金额、银行、手续费/限额，二次确认；
- 幂等键 + 请求超时 + 结果不确定时只查询不重复提交；
- 写入审计（操作人、账户、金额、请求 id、回报）；
- 默认关闭，由用户在账户设置显式开启。

## 7. 安全与验收

- 本地 loopback API 需要 node token；账户 API 与转账 API 单独权限；
- 凭据加密、临时配置文件 0600、日志脱敏、审计不可关闭；
- 验收：
  - UI 添加 2 个 CTP + 1 个 TQ 账户，重启客户端后恢复；
  - 断开一个账户不影响其他账户行情/交易；
  - 汇总权益等于逐账户之和；净敞口视图不改变实际持仓；
  - 结算单可按交易日查询/确认/归档；
  - 银期转账在模拟环境完成查询、转入、转出、流水核对（需银行/期货公司开通权限）。

## 8. 实现对照与验收状态（2026-11-30）

### 已实现

- `TqSdk.Accounts`：AES-256-GCM 保险箱、0600 密钥/原子 JSON、账户增删改、
  分组/标签/启用/银期转账开关；
- `GatewaySupervisor`：每账户独立 `tqsdk-gw`、随机回环端口、0600 配置、
  supervisor 重启、按账户日志、停止清理；
- node `POST/DELETE /accounts`：动态创建/删除独立 TqApi，主账户保护，重复 409，
  loopback 或 node auth 限制，HTTP 审计；
- Desktop 账户管理器、启动/停止/测试连接、顶部账户切换、账户汇总窗口
  （总权益/可用/保证金/浮盈/手续费，逐账户/净敞口切换）；
- CTP `ctp_account` gateway service：结算单查询/确认状态/确认、银行/签约账户/
  银行资金/转账/流水；
- node 结算/转账 REST、转账幂等键缓存、二次确认 UI、转账超时不确定时禁止重复提交；
- `TQSDK_TRANSFER_MAX_AMOUNT`、`TQSDK_TRANSFER_DAILY_LIMIT` 进程级限额。

### 已验证

| 项目 | 结果 |
|---|---|
| 保险箱加密/明文不落盘/编辑保留密文/损坏密文 fail-closed | 7 个单元测试通过 |
| account 动态注册/查询/删除、重复 409、主账户 409、审计 | mock gateway 端到端通过 |
| node 非 CTP 网关结算/转账 | 502 fail-closed 测试通过 |
| 汇总净敞口只聚合展示、不改账户明细 | 2 个单元测试通过 |
| C++ multi-account label/primary | 3 个 gtest 通过 |
| TqSdk client 请求体/URL 密码隔离 | 测试通过 |

### 2026-11-30 修复

- `CtpTdGateway::install_callbacks()` 补齐结算单查询/确认状态、银行/签约账户/
  流水查询、银行余额及转账结果回调；此前只安装行情查询回调，CTP 已回应但
  网关丢弃，node 端只能等到 25s 超时。
- `settlement.confirm_status` 在 CTP 返回 `row=nullptr, bIsLast=true` 时返回
  合法空对象，避免客户端反序列化到 `null`。
- 结算单正文按原始字节拼接后整体 GB18030→UTF-8；银行名称、客户名称、
  转账流水/错误回调文本也统一走 `ctp::cstr`，修复
  `invalid UTF-8 byte at index ...: 0xE7`。
- node 账户/结算/转账 API 改为按请求对端判断 loopback，修复 `bind=0.0.0.0`
  时本机客户端被 403 拒绝；非 loopback 无 token 仍 403。
- 新增 `InstallsSettlementAndTransferCallbacks`、
  `SettlementConfirmStatusNullRowCompletesWithObject`、
  `SettlementGbkContentConvertsToUtf8AcrossChunks`、
  `TransferLimitsAllowsLoopbackWhenBoundToAllInterfaces` 回归测试；
  clean Release CTest 453/453 通过。

### 环境未完成

- 2026-11-29 当前环境对 SimNow 全部前置端口（30001/30002/30003/40001 等）
  TCP 连接均被拒绝，无法完成真实 CTP 登录、结算单、银行/转账验收；
  2026-11-30 网关已可登录 SimNow，但结算/银期查询需重启到新网关后复验，
  仍不得记为真实柜台 PASS。
