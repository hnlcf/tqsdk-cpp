# TQSDK Manager 多网关说明与使用文档

本文档对应 Rust 后端的最终 manager 多网关架构（一个共享行情网关 + 每账户独立交易网关 + 本地/远端 agent）。旧的单网关组合模式、`gw.toml`、`[ipc.*]`、`tqsdk-gw.service` 和旧测试脚本已经清理，仅保留 `.backups/` 备份用于回滚。

英文协议/接口参考见 `docs/REMOTE_GATEWAYS.md`。

## 1. 架构

```text
                   管理端（本机 CLI/API 或 SSH 隧道）
                           │
                           ▼
                 ┌────────────────────┐
                 │     tqsdk-node     │
                 │ 业务 API :18081     │
                 │ Admin API :18084    │
                 │ Registry run/registry.json
                 │ 共享 MarketCore      │
                 │ 每账户 TradingCore   │
                 └──────┬────────┬────┘
                        │        │
           UDS（本机） / mTLS TCP  │ HTTP(S) + token/mTLS
                        │        │
                        ▼        ▼
                 tqsdk-agent    tqsdk-archived
                   │
                   ├── tqsdk-gw (md-tq)         共享行情
                   ├── tqsdk-gw (ctp-simnow-td) 真实 CTP 交易
                   ├── tqsdk-gw (sim-test-td)   本地模拟交易
                   └── ... 动态管理的其他网关
```

原则：

- **一个 node 只有一条共享行情连接**，所有账户共享 `shared_md_gateway`。
- **一个 TD 网关同一时刻只绑定一个账户**；每个账户有独立 TD IPC/TLS 连接。
- Host/Gateway/Account 统一注册表管理，支持本机 UDS agent 和远端 mTLS agent。
- node 注册表不保存 CTP 密码/auth_code；凭证只在 agent 私有 `state_dir`（`0600`/`0700`）。
- agent 负责网关进程生命周期、配置生成、日志轮转、崩溃拉起/孤儿清理。
- archive 是独立数据面进程，不随账户/网关增删启停；支持 HTTPS/mTLS、指标、备份，以及可选的 node 共享行情 tick 源。

### 1.1 当前本机部署

| 组件 | 值 |
|---|---|
| node 业务 API | `http://127.0.0.1:18081` |
| node Admin API | `http://127.0.0.1:18084`（token 认证，审计日志 `run/admin_audit.jsonl`） |
| archive HTTP | `http://127.0.0.1:18093` |
| agent | `run/agent.sock`（Unix Socket），状态目录 `run/agent` |
| 共享 MD 网关 | `md-tq`（managed，TQ 行情） |
| 真实 CTP TD 网关 | `ctp-simnow-td`（managed，SimNow CTP） |
| 本地模拟 TD 网关 | `sim-test-td`（managed，Sim TD） |
| 主账户 | `default` → `ctp-simnow-td` |
| 测试账户 | `sim-test` → `sim-test-td` |
| systemd 用户服务 | `tqsdk-agent.service`、`tqsdk-node.service`、`tqsdk-archived.service` |
| 持续测试服务 | `tqsdk-live-soak.service`、`tqsdk-live-reconcile.service`、`tqsdk-live-infra.service` |
| 定时测试 | `tqsdk-live-manager-smoke.timer`、`tqsdk-live-acceptance-readonly.timer` |
| 告警 | `tqsdk-alert-failed.service` + `logs/alerts.jsonl`（可选 webhook） |

部署根目录：`/home/hnlcf/Applications/tqsdk`

```text
config/
  node.toml                 # manager 模式配置（0600，本机含 token_file/audit_log）
  agent.toml                # 本机 UDS agent 配置（0600）
  archive.toml              # archive 配置（0600）
  shared/cache.toml         # catalog include
run/
  registry.json             # node 注册表（0600，不含 CTP 凭证）
  admin.token               # 可选 admin token 文件（0600，热轮换）
  admin_audit.jsonl         # admin 审计日志（0600）
  agent.sock                # agent UDS（0600）
  agent/                    # agent state/config/log/run/flows（0700）
    state.json              # agent desired state（0600）
    gateways/*.toml         # 生成的网关配置（0600）
    logs/*.log[.N]          # 网关日志及轮转归档（0600）
    run/*.pid, *.sock       # 进程/socket 临时文件
logs/
  alerts.jsonl              # 过渡告警 JSONL
  manager_local_smoke/      # 本地多网关综合测试报告
  full-chain-*.json|log     # 全链路 smoke 报告
  live_soak/ live_reconcile/ live_infra/ live_acceptance/
```

### 1.2 本次本机部署与验证结果（2026-12-14）

已部署 release build-info `7219a37`，并完成部署目录清理：

- 生效服务：`tqsdk-agent.service`、`tqsdk-node.service`、`tqsdk-archived.service` 全部 active。
- 当前用户单元：agent/node/archived、`tqsdk-alert-failed.service`、`tqsdk-live-manager-smoke.service/.timer`、`tqsdk-live-soak.service`、`tqsdk-live-reconcile.service`、`tqsdk-live-infra.service`、`tqsdk-live-acceptance-readonly.service/.timer`。
- 已删除旧部署单元：`tqsdk-gw.service`、`tqsdk-archive-tick.service`、`tqsdk-full-chain-smoke.service/.timer`、`tqsdk-live-acceptance-orders.service/.timer`；相关旧单元文件不再保留。
- 已删除部署目录旧配置：`config/gw.toml`、`config/shared/{ctp,sim,tq,tq_md}.toml`；活跃配置仅保留 `config/node.toml`、`config/agent.toml`、`config/archive.toml`、`config/shared/cache.toml` 和独立的 `singbox-pool.json`。
- 配置备份：`.backups/config-20261214_234824-pre-enhance/`（包含旧 `gw.toml` 与旧 shared 配置）；二进制备份：`.backups/20261214T154835Z`、`.backups/20261214T155052Z`。
- 活跃配置权限全部 `0600`：`config/node.toml`、`config/agent.toml`、`config/archive.toml`；token 文件 `run/admin.token`、`run/agent.token` 为 `0600`；审计 `run/admin_audit.jsonl`、`run/archived.pid` 为 `0600`。

验证结果：

- manager smoke（systemd 运行）：`PASS=39 FAIL=0 WARN=0`，报告 `logs/manager_local_smoke/manager_local_smoke_20261214_235204.md`。
- full-chain smoke（部署目录 `bin/full_chain_smoke.sh`）：PASS，报告 `logs/full-chain-20261214-235206.json`。
- 只读验收（systemd 运行）：`PASS=9 FAIL=0`，报告 `logs/live_acceptance/simnow_acceptance_20261214_235206.md`。
- admin token 热轮换已实测：更新 `run/admin.token` 后旧 token HTTP 401、新 token HTTP 200，CLI/smoke 无需重启即读取新 token。
- 管理 API：`/admin/status`、`/admin/metrics`（Prometheus，每账户与每网关指标）、`/admin/audit`（审计文件 + 环形缓冲）验证通过。
- 多账户持续测试：新 soak 日志 `logs/live_soak/ctp_session_20261214_235140.jsonl` 同时采样 `default` 与 `sim-test` 且顶层/每账户 ready=true；reconcile 输出 `accounts: [default, sim-test]` 且 ready=true；infra 快照包含 agent/smoke 摘要。
- 告警链路实测：重部署期间 infra 记录了 `node` error 告警，恢复后自动记录 `node recovered` info 告警；`logs/alerts.jsonl` 与 `scripts/tqsdk_alert.py` 正常。
- archive：`/metrics` 报告 schema_version 3、kline_rows 6130387、kline_series 188、tick running=1/symbols=180；`run/archived.pid` 单写者保护实测拒绝第二个 `tqsdk-archived` 启动；`/v1/backup` 导出备份由自动化测试覆盖（live DB 约 1.2GB，未在交易时段执行全量导出）。
- 自动化测试新增：admin token_file/audit/metrics/HTTPS mTLS、agent token_file/log rotation/orphan cleanup/metrics、archive metrics/export backup/node shared-MD tick feed，以及原有 manager/split/mTLS 测试全部通过。

### 1.3 增强版部署与验证结果（2026-12-15）

在 2026-12-14 基础上部署增强版（Option 分析、转账持久化与 CTP bridge 转账 RPC、admin CORS/archive 备份代理、归档备份保留与离线恢复、Web 管理控制台、证书/告警/保留清理/定时备份/CI 增强）：

- 生效服务：`tqsdk-agent`、`tqsdk-node`、`tqsdk-archived`、`tqsdk-web` 全部 active；live soak/reconcile/infra 与 backup/retention/cert-rotate/acceptance/smoke timers 已启用。
- Web 控制台：`http://127.0.0.1:18085` 提供静态 SPA，`/api/*` 与 `/api/stream` WebSocket 代理到 node，`/admin-api/*` 代理到 admin；实测 `/healthz`、首页、静态资源、`/api/readyz`、WS 订阅、`/admin-api/admin/status|metrics|audit|archive/status` 均正常。
- 公共 API：`/capabilities` 显示 option analytics/surface/transfer 支持状态；live `/catalog/options/products`、`/catalog/option-chain/CSI.000300`、`/option/analytics/CSI.000300`、`/option/surface/CSI.000300` 全部 HTTP 200；`/transfer/limits` 正常，`run/transfer_book.json` 持久化配置已生效。
- Admin：`allowed_origins` CORS 预检实测 204 + 正确响应头，非法来自 403；通过 admin 代理触发 live archive 全量备份 4.5s 完成（6 个文件、约 280MB），返回 `pruned=0`；`tqsdk-archive-cli restore` 将 live 备份恢复到临时库并校验 `kline_rows=6130387`，重复恢复在无 `--force` 时拒绝，`--force` 保留 `.pre-restore-*` 旧库。
- 运维：cert-rotate/retention oneshot 服务实测成功；infra 新快照包含 `certificates`（`ok=true`, 0 个本地证书）与 `disk`（84%, logs 9MB）；manager smoke `PASS=39 FAIL=0 WARN=0`，只读验收 9 项全部 PASS。
- 自动化：`cargo test --workspace` 全通过；`cargo clippy --workspace --all-targets -D warnings` 通过；web `typecheck/test/build` 通过（28 文件 / 105 测试）；alert/retention Python 单元测试通过；archive ops 测试覆盖备份保留剪枝与离线恢复。

## 2. 配置文件

| 仓库文件 | 用途 |
|---|---|
| `config/node.manager.toml.example` | node manager 配置模板（admin token_file/TLS/audit_log、serve、hosts、external gateways） |
| `config/agent.toml.example` | agent 配置模板（token_file、日志轮转、process/systemd supervision、远端 mTLS） |
| `config/archive.toml.example` | archive 配置模板（HTTP/TLS、backup_dir、tick source） |
| `config/manager/md-gateway.example.json` | managed TQ MD 网关请求 |
| `config/manager/td-ctp-gateway.example.json` | managed CTP TD 网关请求（占位符） |
| `config/manager/td-sim-gateway.example.json` | managed Sim TD 网关请求 |
| `config/manager/account.example.json` | 账户绑定请求 |
| `config/manager/host-remote-agent.example.json` | 远端 mTLS agent host 请求 |
| `config/manager/README.md` | 创建顺序与 curl 示例 |
| `config/README.md` | 配置地图与规则 |

### 2.1 node 关键配置

```toml
primary_account = "default"

[include]
files = ["shared/cache.toml"]

[manager]
enabled = true
registry_file = "run/registry.json"
controller_id = "node-local"

[admin]
enabled = true
bind = "127.0.0.1"          # 非 loopback 必须 admin.tls + require_client_cert = true
port = 18084
token_file = "run/admin.token"   # 每请求重新读取，支持热轮换；也可用静态 token
audit_log = "run/admin_audit.jsonl"

[serve]
bind = "127.0.0.1"
port = 18081
symbols = []

[[hosts]]
id = "local"
socket = "run/agent.sock"
token = "replace-with-agent-token"
```

说明：

- 旧 `[ipc.*]`、`[[accounts]] ipc` 配置已移除；manager 配置中每个账户必须有 `id` 和 `td_gateway`。空账户启动用于动态 bootstrap 是允许的。
- `[manager].enabled = false` 会报错（旧兼容模式已删除）。
- admin token 支持 `token` 或 `token_file`；`token_file` 在每次请求时读取，使用原子替换文件即可轮换，无需重启。
- audit 日志只记录时间、方法、路径、状态码、是否认证成功，不记录请求体/token。
- 非 loopback admin 必须配置 `[admin.tls]`（证书/私钥 + CA）且 `require_client_cert = true`。

### 2.2 agent 关键配置

```toml
[agent]
id = "local"
socket = "run/agent.sock"
token_file = "run/agent.token"   # 或 token = "..."
state_dir = "run/agent"
gateway_bin = "/home/hnlcf/Applications/tqsdk/bin/tqsdk-gw"
restart_delay_ms = 1000

# 网关日志轮转（启动/重启网关时检查大小）
log_max_bytes = 10485760
log_keep_files = 3

# process（默认）：agent 直接监督子进程
# systemd：通过 systemd-run --user 创建 tqsdk-gw-<id> 临时单元
supervision = "process"
```

agent 加固行为：

- 启动前清理 `state_dir/run/*.pid`：若对应 PID 的命令行仍指向本 agent 的网关配置（上一次 agent 异常退出遗留的孤儿网关），发送 TERM/KILL 后清理 pid/socket 文件。
- 每次拉起网关前检查并轮转 `<id>.log` 为 `.1`、`.2`、...，保留 `log_keep_files` 份。
- 写入 `run/<id>.pid`；停止/退出/删除网关时清理。
- `/metrics`（需要 token）输出 Prometheus 指标：agent uptime、gateway 数、各网关 state/restarts/config_version。
- `agent.token_file` 同样每请求读取，支持热轮换；node 的 host token 需要同步更新才能继续控制。
- 远端模式：`bind = "0.0.0.0:18443"` + `[agent.tls]`（CA/服务端证书/私钥、`require_client_cert=true`）。

### 2.3 archive 配置

```toml
[archive]
db = "archive/archive.duckdb"
jobs_file = "run/jobs.json"
backup_dir = "archive/backups"
ticks_dir = "archive/ticks"

[archive.tick]
enabled = true
batch_size = 2000
flush_interval_ms = 5000
source = "tq"   # "tq" 自己连 TQ；"node" 消费 node 共享 MD WebSocket，避免重复 TQ 连接
# node_url = "ws://127.0.0.1:18081/stream"
# node_account = "default"
# node_token = ""

[archive.http]
bind = "127.0.0.1"
port = 18093
token = ""

# [archive.http.tls] 非 loopback 必需 HTTPS/mTLS
```

- daemon 启动时通过 `control.pid_file` 做单写者检查，阻止同一部署/DB 启动第二个 `tqsdk-archived`。
- `POST /v1/backup` / `tqsdk-archive-cli backup`：通过 DuckDB `EXPORT DATABASE ... (FORMAT PARQUET)` 导出到 `backup_dir/backup_<ms>/`，返回文件数和总字节数。
- `GET /metrics`（需要 token）：schema 版本、kline 行/序列数、tick 状态、各状态 job 数。
- `tick.source = "node"` 时连接 node `/stream`，订阅 node 共享 MD 中的行情，将 snapshot/diff 中的 quotes 合并后按与 TQ tick collector 相同的格式写入 Parquet。node 的 serve auth 开启时通过 `archive.tick.node_token` 传入 token。

## 3. 部署与启动

### 3.1 构建与部署（manager-only）

```bash
cd /home/hnlcf/dev/tqsdk_cpp
./scripts/build_backend.sh --release --test --offline --jobs "$(nproc)"
pnpm --dir board typecheck && pnpm --dir board test && pnpm --dir board build
./scripts/deploy_backend.sh --dry-run
./scripts/deploy_backend.sh --install-units
```

`deploy_backend.sh` 已改为 manager-only：

- 默认重启单元：`tqsdk-agent.service`、`tqsdk-node.service`、`tqsdk-archived.service`、`tqsdk-web.service`。
- 不再安装/校验/启动 `tqsdk-gw.service` 或 `gw.toml`。
- 新装配置从 `node.manager.toml.example`、`agent.toml.example`、`archive.toml.example` 以及非敏感 `shared/cache.toml` 复制。
- 备份/切换 `bin/`、`lib/` 和 `web/`（`board/apps/web/dist` -> `<部署目录>/web`）。
- 安装并更新 agent/node/archive/web、告警、manager smoke、soak/reconcile/infra/read-only acceptance、archive backup/retention/cert-rotate 的 systemd 单元模板，以及 `prometheus/` 示例。
- 重启后校验 node/archive/web `/healthz` 以及 agent 单元 active；失败自动回滚二进制和 web。
- Web 控制台由 `bin/tqsdk_web.py` 在 `127.0.0.1:18085` 提供：`/api/*` 反代 node `18081`（含 `/api/stream` WebSocket），`/admin-api/*` 反代 admin `18084`；远程访问用 SSH 隧道/VPN/TLS 反代。

首次全新部署后需要编辑 `config/node.toml`（admin/agent token、可选 `serve.transfer_store`、`admin.allowed_origins`）、`config/agent.toml`，然后启用：

```bash
systemctl --user enable --now tqsdk-agent.service tqsdk-node.service tqsdk-archived.service tqsdk-web.service
systemctl --user enable --now tqsdk-archive-backup.timer tqsdk-retention.timer tqsdk-cert-rotate.timer \
  tqsdk-live-acceptance-readonly.timer tqsdk-live-manager-smoke.timer
```

### 3.2 初始化网关和账户

推荐使用 CLI 或 provisioning 脚本：

```bash
# 查看状态
python3 /home/hnlcf/dev/tqsdk_cpp/scripts/tqsdk_admin.py -c config/node.toml status

# 只创建 md-tq、sim-test-td 和 sim-test 账户（无 CTP JSON 时跳过 CTP）
python3 /home/hnlcf/dev/tqsdk_cpp/scripts/provision_manager_local.py \
  --node-config config/node.toml

# 真实 CTP 网关：先复制示例并填写凭证（仅在部署机本地保存，0600）
cp config/manager/td-ctp-gateway.example.json config/manager/td-ctp.local.json
chmod 600 config/manager/td-ctp.local.json
python3 /home/hnlcf/dev/tqsdk_cpp/scripts/provision_manager_local.py \
  --node-config config/node.toml \
  --ctp-json config/manager/td-ctp.local.json
```

或使用 `scripts/tqsdk_admin.py gateways create --file ...` / `accounts add --file ...` 手动创建。脚本幂等：已存在的网关/账户默认跳过，`--update-existing` 才更新（更新 managed 网关会重启该网关进程）。

### 3.3 从旧单网关迁移

旧配置/旧单元/旧脚本已从仓库移除，部署目录中的旧配置也已备份到 `.backups/config-*` 并清理。迁移流程：

1. 备份旧部署配置与旧二进制（部署脚本备份 `.backups/<stamp>/bin|lib`，配置备份 `.backups/config-<stamp>`）。
2. 停止旧测试与旧单网关，确保同一 CTP 账户不会被两个进程同时登录。
3. 按第 3.1 节部署新版本并写 manager 配置。
4. 用旧配置中的 CTP/TQ 参数填写 `td-ctp.local.json`（或临时提供 `--shared-dir` 让 provisioning 脚本读取旧 shared 配置），通过 admin API 创建 managed 网关/账户。
5. 验证 `default`/`sim-test` ready 后重新启用新版本测试服务。
6. 确认稳定后删除临时旧配置副本；`.backups/` 中的旧配置保留用于审计/回滚。

### 3.4 回滚说明

旧版组合模式代码已在仓库中删除，不能用当前二进制读取旧 `gw.toml`/`node.toml`。回滚需要：

1. 停止 `tqsdk-agent`、`tqsdk-node`、`tqsdk-archived`、`tqsdk-web`。
2. 恢复 `.backups/<stamp>/bin`、`lib`、`web` 旧内容（或检出旧 git 提交重新构建）。
3. 恢复 `.backups/config-<stamp>/` 中的旧 `node.toml`/`gw.toml`/旧 shared 配置（配置升级前的增强备份位于 `.backups/config-*-ops-config/`）。
4. 旧 `tqsdk-gw.service` 模板已不再由 deploy 安装；如仍保留旧用户单元则显式启动，否则按旧版本说明重新创建 unit。启动前确保新 managed CTP 网关已停止。

## 4. 日常使用

### 4.1 管理 CLI（`scripts/tqsdk_admin.py`）

自动从 `node.toml` 读取 admin URL、token（支持 token_file 和 admin TLS）：

```bash
cd /home/hnlcf/Applications/tqsdk
ADMIN_PY=/home/hnlcf/dev/tqsdk_cpp/scripts/tqsdk_admin.py
python3 $ADMIN_PY -c config/node.toml status
python3 $ADMIN_PY -c config/node.toml audit --limit 50
python3 $ADMIN_PY -c config/node.toml metrics
python3 $ADMIN_PY -c config/node.toml hosts list
python3 $ADMIN_PY -c config/node.toml gateways list
python3 $ADMIN_PY -c config/node.toml gateways get md-tq
python3 $ADMIN_PY -c config/node.toml gateways create --file config/manager/md-gateway.example.json
python3 $ADMIN_PY -c config/node.toml gateways update md-tq --file new-md.json
python3 $ADMIN_PY -c config/node.toml gateways restart md-tq
python3 $ADMIN_PY -c config/node.toml gateways delete md-tq --force
python3 $ADMIN_PY -c config/node.toml accounts list
python3 $ADMIN_PY -c config/node.toml accounts add --file config/manager/account.example.json
python3 $ADMIN_PY -c config/node.toml accounts delete sim-test --force
python3 $ADMIN_PY -c config/node.toml market-data set md-tq
python3 $ADMIN_PY -c config/node.toml archive status
```

也可继续使用 curl + `x-tqsdk-admin-token`/Bearer；所有 admin GET 返回脱敏信息，注册表不含 CTP 凭证。

### 4.2 Admin API 安全、指标与 Web 控制台

- `GET /admin/audit?limit=100`：最近管理操作（内存环形缓冲 500 条 + `audit_log` JSONL 文件）。
- `GET /admin/metrics`：Prometheus 文本格式（node up、MD connected/ready、账户数、网关数、host 数、每账户 ready/md_ready/td_ready、每网关 state/restarts）。
- `POST /admin/archive/backup?keep=N`：代理 archive `/v1/backup`（默认使用 `archive.backup_keep`），返回导出路径、文件数/字节数和 `pruned`。
- admin TLS：`[admin.tls]` 支持 HTTPS，非 loopback 强制 `require_client_cert = true`；`scripts/tqsdk_admin.py` 支持读取节点配置中的 admin TLS 证书/CA。
- CORS：`[admin] allowed_origins = ["http://127.0.0.1:5173", ...]` 允许指定浏览器源直接访问 admin API（支持 `OPTIONS` 预检、`Vary: Origin`，不允许的源返回 403）；经同源 `tqsdk_web.py` `/admin-api` 代理时无需 CORS。
- 管理 CLI 与 Web：既有 SolidJS 前端新增「管理」页（`?view=admin`），连接信息在浏览器 localStorage 保存 admin 地址/token；生产由 `tqsdk_web.py` 同源提供（`http://127.0.0.1:18085`），开发用 Vite `/admin-api` 代理到 `127.0.0.1:18084`。
- token 轮换：
  ```bash
  NEW=$(openssl rand -hex 24)
  printf '%s\n' "$NEW" > /home/hnlcf/Applications/tqsdk/run/admin.token.new
  chmod 600 /home/hnlcf/Applications/tqsdk/run/admin.token.new
  mv /home/hnlcf/Applications/tqsdk/run/admin.token.new /home/hnlcf/Applications/tqsdk/run/admin.token
  ```
  `token_file` 路径每请求重读，旧 token 立即失效，无需重启 node（CLI 和 smoke 脚本也会读取最新文件）。

### 4.3 账户、网关、共享行情

- 首次创建 MD 网关会自动成为 `shared_md_gateway`；切换用 `PUT /admin/market-data` 或 CLI `market-data set`。
- 不支持每账户独立 MD 覆盖（`md_gateway` 与 shared 不同会被拒绝）。
- 删除账户检查未成交委托/持仓，默认拒绝，`force=true` 强制删除；删除主账户提升下一账户。
- 删除网关检查账户引用；shared MD 需 `--force`；删除 managed 网关会通知 agent 停进程并清理生成配置。
- 创建 managed 网关时若 TD 省略 `controller_id`，node 自动写入自己的 controller；TD 网关单控制器租约防止第二 node 抢占。
- 外部网关通过 `mode=external` 注册；非 loopback TCP 必须提供 `data_tls`。
- 期权分析：`GET /catalog/options/products`、`GET /catalog/option-chain/{underlying}`、`GET /option/analytics/{underlying}`、`GET /option/surface/{underlying}`；支持 European Black-Scholes、American CRR、隐含波动率、`expire_datetime`/`window`/`model`/`steps` 参数。无行情/spot 时 analytics/surface 返回 400，未知标的 404，catalog 未加载 503。
- 银行转账：`GET /transfer/limits`、`GET /transfer/banks|registration|serial`、`POST /transfer|/transfer/balance`；CTP TD 网关通过 C++ bridge RPC `transfer.banks/registration/serial/bank_balance/submit` 实现。幂等记录/日限额持久化到 `[serve] transfer_store = "run/transfer_book.json"`（原子写入、`0600`、脱敏且重启后保留）。

### 4.4 远端主机与证书

生成/轮换静态 PKI：

```bash
./scripts/gen_mtls_certs.sh --out-dir config/tls \
  --dns agent-a.internal --dns gateway-a.internal --ip 10.0.0.12
# 轮换 leaf（保留 CA）：
./scripts/gen_mtls_certs.sh --out-dir config/tls --reuse-ca --force
```

输出 `ca.pem/key`、`agent.pem/key`、`node.pem/key`、`gateway.pem/key`、`archive.pem/key`；SAN 自动包含 `localhost`、`127.0.0.1`、`::1` 及传入的 DNS/IP；私钥/证书 `0600`，目录 `0700`。更新 leaf 后重启对应 agent/node/archive 服务。

证书生命周期自动化：

```bash
# 无入站/远端主机生成 CSR（私钥留在本机），在 CA 主机签名：
./scripts/gen_mtls_certs.sh --out-dir config/tls --csr-only --name remote-agent --dns agent-a.internal
./scripts/gen_mtls_certs.sh --out-dir config/tls --sign-csr remote-agent.csr --name remote-agent --force
# 本地 leaf 到期前 30 天自动续期（保留现有 SAN，旧证书归档 .rotated-*）：
./scripts/rotate_mtls_certs.sh --out-dir config/tls --renew-days 30 --reload
# 查看剩余天数（infra monitor 每分钟调用，30 天内/过期会告警）：
python3 scripts/tqsdk_cert_status.py --home /home/hnlcf/Applications/tqsdk --warn-days 30
```

`tqsdk-cert-rotate.timer` 每周六 04:00 运行；`tqsdk_cert_status.py` 自动扫描配置引用的证书和 `config/tls/*.pem`，由 infra monitor 检测过期/即将过期并告警。

添加远端 agent host 使用 `config/manager/host-remote-agent.example.json`（HTTPS+mTLS）；远端 managed TD 网关 `ipc` 使用 `tcp` + TLS + `advertise_host`。NAT 无入站场景优先使用 VPN/WireGuard，或使用 `scripts/reverse_ssh_tunnel.sh` 在远端 NAT 主机建立反向 SSH 端口转发（agent 18443 + 各网关 TCP 端口，node 侧用 `127.0.0.1` 地址和原 mTLS `server_name`）；尚未实现节点主动接管的原生反向 gateway 协议。

### 4.5 日志、告警与指标

- 网关日志：`run/agent/logs/<id>.log`，达到 `log_max_bytes` 轮转为 `.1`...`.N`；权限 `0600`。
- node/agent/archive/web 日志走 journald；web 控制台访问/代理日志也写 journald。
- infra monitor 每分钟写入 `logs/live_infra/infra_<date>.jsonl`，包含 readyz、metrics、archive、archive_status、tick、agent 状态、最新 manager smoke 摘要、TLS 证书状态和磁盘/日志目录大小；node/archive/agent/tick/smoke/证书/磁盘/日志异常时调用 `scripts/tqsdk_alert.py`，恢复时记录 info 级恢复告警。
- `tqsdk_alert.py` 支持：默认 300s 去重、重复 3 次升级为 critical、`--action silence --source ... --match ... --silence-minutes N --reason ...` 临时静默、`--action list-silences` 查看；恢复 info 告警会清除该 source 的去重状态。Webhook 支持 `TQSDK_ALERT_WEBHOOK_URL`、Bearer token `TQSDK_ALERT_WEBHOOK_TOKEN` 和重试 `TQSDK_ALERT_WEBHOOK_RETRIES`，状态保存在 `logs/alert_state.json`/`alert_silences.json`（`0600`）。
- systemd 服务失败时 `OnFailure=tqsdk-alert-failed.service` 也会记录告警。
- 定时运维：`tqsdk-archive-backup.timer` 每日 03:15 执行 `tqsdk-archive-cli backup`（默认保留 `archive.backup_keep=7` 个最近备份）；`tqsdk-retention.timer` 每日 03:30 清理过期测试日志/告警归档/旧备份（`scripts/tqsdk_retention.py`，支持 `--dry-run`，始终保留最近 N 个备份）；`tqsdk-cert-rotate.timer` 每周六 04:00 续期证书；`tqsdk-archive-update.timer` 每日 07:05 运行 `run_archive_update.sh`，提交 priority 增量 `update` 后顺序派生 `10m/1M/3M/12M`，若已有活跃归档任务则跳过，结果写入 `logs/archive_update/last-run.json`。`scripts/gen_singbox_pool.py` 支持 `--balanced-groups`（默认 8）生成 `127.0.0.1:10820..10827` 分片 `urltest` 故障转移入站，默认以 `https://openmd.shinnytech.com/` 作为 urltest 探测地址，`--node-failover` 可将 per-node 入站也路由到分片故障转移组；`tqsdk-singbox-pool.service` 模板随部署单元安装。
- 离线恢复：`tqsdk-archive-cli -c config/archive.toml restore <backup-dir> --db <target.duckdb> [--force]`；先导入临时库并校验 schema/行数，再原子替换；目标已存在需 `--force`，旧库保留为 `.pre-restore-<stamp>`。恢复线上库前先停止 `tqsdk-archived`。
- 指标端点汇总：node public `/metrics`（原有 JSON 指标）、`GET /admin/metrics`（Prometheus，Bearer token）、agent `/metrics`（Prometheus，需 agent token）、archive `/metrics`（Prometheus，需 archive token）。Prometheus 抓取与告警规则示例见 `deploy/prometheus/`（部署目录 `prometheus/`），Prometheus 可用 `authorization.credentials_file` 读取 `run/admin.token`，轮换 token 无需重载。

## 5. 测试体系

### 5.1 本地多网关综合测试

```bash
python3 /home/hnlcf/dev/tqsdk_cpp/scripts/manager_local_smoke.py \
  --node-config config/node.toml \
  --report-dir logs/manager_local_smoke
```

覆盖：admin 认证、hosts/gateways/accounts、两账户 ready、共享 MD 行情、账户隔离、真实账户只读+结算单、Sim 下单/撤单/拒单、指定账户 WebSocket、archive 状态、临时 Sim 网关/账户动态创建/重启/删除。FAIL 时退出码非 0，并由 systemd OnFailure 写告警。

`tqsdk-live-manager-smoke.timer` 在每个交易日 09:10:30 / 21:10:30 自动运行。

### 5.2 全链路 smoke

```bash
./scripts/full_chain_smoke.sh
# 可选冷重启：
TQSDK_SMOKE_RESTART=1 ./scripts/full_chain_smoke.sh
```

manager-only 只读检查：agent active、旧 gw 不存在、readyz、catalog、quote、accounts、admin manager status、archive health/status/tick；默认不改配置、不重启服务。

### 5.3 多账户持续测试

- `tqsdk-live-soak.service`：`ctp_session_soak.py --accounts default,sim-test`，5 秒采样两个账户，按账户统计 expected/unexpected gap，顶层 `accounts` 字段包含每账户快照；`ready` 表示所有账户均 ready。
- `tqsdk-live-reconcile.service`：每 15 分钟对 `default,sim-test` 做对账快照，输出顶层兼容字段 + 每账户 `accounts`。
- `tqsdk-live-infra.service`：每分钟健康/指标/agent/smoke 摘要 + TLS 证书/磁盘/日志/tick 告警；新字段见 `logs/live_infra/infra_*.jsonl`。
- `tqsdk-live-acceptance-readonly.timer`：09:05/21:05 运行只读验收，`TQSDK_ACCEPTANCE_ACCOUNT=default`（脚本已支持 `--account`，可在需要时对 sim-test 等账户单独运行）。
- 运维 timer：`tqsdk-archive-backup.timer`（每日 03:15）、`tqsdk-retention.timer`（每日 03:30）、`tqsdk-archive-update.timer`（每日 07:05）、`tqsdk-cert-rotate.timer`（每周六 04:00）。
- 旧真实账户下单验收 timer 已移除：默认真实 SimNow 可用资金偏低，旧限价单会得到 `CTP:资金不足` 拒绝；写路径由 `sim-test` 的 manager smoke 覆盖，真实 CTP 写验收需补充资金后手动运行 `simnow_acceptance.py --orders --yes --account default`。

### 5.4 单元/集成测试

```bash
cd /home/hnlcf/dev/tqsdk_cpp
cargo fmt --all -- --check
cargo clippy --offline --workspace --all-targets -- -D warnings
cargo test --offline --workspace
./scripts/ci_manager_smoke.sh
python3 scripts/test_tqsdk_alert.py -v
python3 scripts/test_tqsdk_retention.py -v
pnpm --dir board typecheck && pnpm --dir board test && pnpm --dir board build
./scripts/coverage.sh --offline
```

新增覆盖：options 定价/Greeks/IV 与 option API、transfer book 持久化/脱敏、admin CORS/archive backup 代理、archive 备份保留/离线恢复、alert 去重/升级/静默/webhook 重试、retention 清理、Web admin client/页面测试。完整测试清单包括 admin token_file 热轮换/audit/metrics/HTTPS mTLS、agent token_file/log rotation/orphan cleanup/metrics、archive metrics/DuckDB export backup/node shared-MD tick feed、原有 manager/split/mTLS 测试。

CI（`.github/workflows/ci.yml`）：后端 fmt/clippy/fixture smoke/coverage + Python ops 脚本测试 + Web typecheck/test/build；soak 工作流改为 manager 模式 `ctp_session_soak.py --accounts`。

## 6. 旧版清理清单

仓库已删除：

- node 旧组合单网关运行时代码（`runtime/connection.rs`、`run_ipc`）、旧 `[ipc.*]`/`ipc` 账户配置解析与旧测试
- `config/gw.toml`、`config/node.toml`、`config/node.toml.example`、`config/ipc/*`、`config/live.local.env.example`、旧 `config/archive.toml`、旧 `config/shared/{ctp,sim,tq,tq_md}.toml`
- `deploy/systemd/tqsdk-gw.service`
- `scripts/run_live.sh`、`scripts/ctp_recovery_test.sh`、`scripts/ctp_week_*`；`ctp_session_soak.py` 中旧进程管理代码
- 文档中旧 `gw.toml`/单网关部署说明已更新为本文件和 manager 流程

部署目录已清理（备份保留于 `.backups/`）：

- 旧 `tqsdk-gw.service`、旧 `tqsdk-live-acceptance-orders.*`、旧 `tqsdk-full-chain-smoke.*` 等旧单元
- `config/gw.toml`、旧 `config/shared/{ctp,sim,tq,tq_md}.toml`（仅保留 `shared/cache.toml`）
- 旧测试 service 已替换为仓库模板渲染的 manager 多账户版本；旧日志保留

## 7. 常见问题

| 现象 | 排查方向 |
|---|---|
| node 配置报 legacy/manager 错误 | 旧 `[ipc.*]`/`ipc` 账户已不支持；使用 manager 配置 `td_gateway` |
| admin 401 | 检查 token 或 token_file 内容；token_file 每请求重读，确认权限 0600 |
| admin 无法远程访问 | 非 loopback 必须 `[admin.tls]` + `require_client_cert=true`；或使用 SSH 隧道 |
| agent 不可达 | `systemctl --user is-active tqsdk-agent`；检查 `run/agent.sock` 与 token 文件 |
| 网关反复重启 | 查看 `run/agent/logs/<id>.log` 及 `.1` 归档；检查生成的 `run/agent/gateways/<id>.toml` |
| TD 租约/身份拒绝 | 确认 `controller_id` 一致、旧网关进程未残留、没有第二个 node 使用同一 TD 网关 |
| 账户删除 409 | 有挂单/持仓，先撤单平仓或确认后 `--force` |
| archive 备份失败 | 检查 `backup_dir` 可写、目标目录不存在非空冲突；备份是 DuckDB EXPORT 目录，不是单文件 |
| archive 恢复失败 | 目标库已存在需 `--force`；恢复线上库前先停止 `tqsdk-archived`；查看 CLI 输出的校验错误 |
| archive 启动报 single writer | 同一 pid_file 已有存活 `tqsdk-archived`；先停止旧进程 |
| tick source=node 无数据 | 检查 `node_url`、`node_account`、serve auth token；node `/stream` 订阅事件是否有行情 |
| 告警未推送 | 检查 `logs/alerts.jsonl`、`logs/alert_state.json`；如配置了 webhook 看 infra journal 重试报错；检查是否被 `--action silence` 静默 |
| 服务失败记录 | `journalctl --user -u tqsdk-alert-failed.service` / `logs/alerts.jsonl` |
| 证书到期告警/续期 | `python3 scripts/tqsdk_cert_status.py --home <部署目录> --warn-days 30`；确认 `config/tls/ca.*` 存在且 `tqsdk-cert-rotate.timer` 已启用 |
| 磁盘/日志过大 | 查看 `logs/live_infra` 的 `disk` 字段；手动运行 `python3 bin/tqsdk_retention.py --home <部署目录> --dry-run` 后再执行 |
| Web 管理页打不开 | 检查 `tqsdk-web.service`、`http://127.0.0.1:18085/healthz`；通过 SSH 隧道/VPN 访问 18085；admin 页需在连接设置中填 admin 地址/token |
| 直接跨域访问 admin 403 | 在 `[admin] allowed_origins` 添加浏览器页面的完整 origin（协议+主机+端口） |
| 回滚 | 见 3.4；仓库旧模式代码已删除，需恢复备份二进制/配置或旧提交 |

## 8. 当前限制

- 证书为本地静态 PKI + CSR 签发/自动续期/到期告警；未内置 ACME 客户端，公网证书可通过 `--csr-only` 导出 CSR 交由外部 CA 签发。
- 无节点主动接管的原生反向 gateway（NAT 后主动建连）模式；跨机需直连 TLS、VPN/WireGuard，或使用 `scripts/reverse_ssh_tunnel.sh` 反向 SSH 转发。
- 不支持每账户独立 MD 网关覆盖（全部账户共享一个 MD 网关）。
- 期权支持 European Black-Scholes / American CRR 与二分法 IV；不包含奇异期权、波动率曲面校准。
- 银行转账 RPC 已在 C++ bridge 实现并由 CTP 网关透传，但真实银行通道取决于 CTP 柜台，尚未进行真实银行转账验收；非 CTP 适配器仍返回明确 unsupported。
- 旧单网关模式已删除，不能再用新二进制加载旧 `gw.toml`/`[ipc.*]` 配置。

## 9. 相关文档

- `docs/REMOTE_GATEWAYS.md`：英文架构/API/限制参考。
- `docs/BACKEND_ARCHITECTURE.md`：后端整体架构、部署和限制。
- `config/README.md`、`config/manager/README.md`：配置与 API 示例。
- `scripts/manager_local_smoke.py`、`scripts/tqsdk_admin.py`、`scripts/provision_manager_local.py`、`scripts/tqsdk_alert.py`。
