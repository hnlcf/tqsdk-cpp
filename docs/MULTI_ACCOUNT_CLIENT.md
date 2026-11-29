# 客户端多账户、结算单与银期转账（E/F）

> 状态：设计已确认，待实现。决策日期 2026-11-29。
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
- 密码、auth code 使用 AES-GCM 加密；密钥优先放 OS keyring
  （Windows DPAPI / Linux Secret Service），无 keyring 时退回权限 0600 的随机
  密钥文件；
- 凭据不写日志、不进入 URL、不出现在崩溃转储的普通文本字段；
- 删除账户必须二次确认；默认只停用不删除密文，用户明确删除才清除。

### 动态网关

为每个 CTP 账户启动独立 `tqsdk-gw` 子进程：

- 客户端生成仅当前用户可读的临时配置（0600），随机回环 TCP/UDS，密码只存在
  子进程配置/内存中；启动成功后不必长期保留明文配置文件；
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
- 所有动态账户 API 仅允许 loopback/带 node token，写审计日志；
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
- `ReqQueryBankAccountMoneyByFuture` 查询银行资金；
- `ReqFromBankToFutureByFuture` 银行→期货；
- `ReqFromFutureToBankByFuture` 期货→银行；
- `ReqQryTransferSerial` 查询转账流水。

node REST：`GET /transfer/banks`、`GET /transfer/balance`、
`POST /transfer`、`GET /transfer/serial`；客户端所有转账必须：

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
