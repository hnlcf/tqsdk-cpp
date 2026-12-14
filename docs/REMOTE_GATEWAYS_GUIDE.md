# TQSDK 跨机多网关说明与使用文档

本文档对应 Rust 重写版本中的“共享行情 + 多交易网关 + 动态账户 + 本地/远端 Agent”架构，面向部署、运维和日常使用。英文接口/协议参考见 `docs/REMOTE_GATEWAYS.md`。

## 1. 架构说明

### 1.1 拓扑

```text
                   管理端（本机或 SSH 隧道）
                           │  HTTP + admin token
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
           UDS（本机） / mTLS TCP  │ HTTP(S) + token
                        │        │
                        ▼        ▼
                 tqsdk-agent    tqsdk-archived
                   │
                   ├── tqsdk-gw (md-tq)         共享行情
                   ├── tqsdk-gw (ctp-simnow-td) 真实 CTP 交易
                   ├── tqsdk-gw (sim-test-td)   本地模拟交易
                   └── ... 动态创建的其他网关
```

核心原则：

- 一个 node 只建立 **一条共享行情连接**；所有账户共享该行情网关。
- 每个交易账户绑定 **一个独立的 TD 网关**，一个 TD 网关同一时刻只服务一个账户。
- 网关可以在本机，也可以在其他机器；node 通过统一的 Host/Gateway/Account 注册表管理。
- `tqsdk-agent` 只负责网关进程生命周期、配置生成、状态持久化和重启恢复；CTP 密码/auth_code 只保存在 agent 的私有目录（`0600`/`0700`），node 注册表不保存 CTP 凭证。
- `tqsdk-archived` 是独立数据面进程，不随账户/网关增删改而启停；node 通过 `archive_url` 访问它。
- 旧的单网关 MD+TD 配置仍然兼容；新部署建议使用 manager 模式。

### 1.2 资源关系

- **Host**：agent 控制端点，本机为 Unix Socket，远端为 HTTPS+mTLS。
- **Gateway**：
  - `managed`：由 agent 托管子进程，创建/更新/重启/删除通过 node admin API 下发到 agent。
  - `external`：网关进程由外部管理，node 只保存连接端点和 TLS 客户端配置。
- **Account**：绑定一个 `td_gateway`；共享行情通过 `[manager].shared_md_gateway` 指定，或由第一个 MD 网关自动选中。
- TD 网关启动时 node 会向 Hello 写入 `controller_id`、MD/TD 能力；gateway 校验身份、能力以及单控制器租约。managed TD 网关如果未显式提供 `controller_id`，node 自动填入自身 `controller_id`。

### 1.3 当前本机多网关部署

当前机器只有本机多网关条件，因此使用“1 个本机 agent + 1 个共享 MD 网关 + 多个本机 TD 网关”：

| 组件 | 值 |
|---|---|
| node 业务 API | `http://127.0.0.1:18081` |
| node Admin API | `http://127.0.0.1:18084`（仅 loopback，token 认证） |
| archive HTTP | `http://127.0.0.1:18093`（独立进程，未改动） |
| agent | `run/agent.sock`（Unix Socket），状态目录 `run/agent` |
| 共享 MD 网关 | `md-tq`（managed，TQ 行情） |
| 真实 CTP TD 网关 | `ctp-simnow-td`（managed，SimNow CTP） |
| 本地模拟 TD 网关 | `sim-test-td`（managed，Sim TD） |
| 主账户 | `default` → `ctp-simnow-td` |
| 测试账户 | `sim-test` → `sim-test-td` |
| systemd 用户服务 | `tqsdk-agent.service`、`tqsdk-node.service`、`tqsdk-archived.service` |
| 旧单网关服务 | `tqsdk-gw.service` 停止并禁用（保留配置/单元以便回滚） |

部署路径：`/home/hnlcf/Applications/tqsdk`

```text
config/
  node.toml                 # 新 manager 模式配置（0600）
  agent.toml                # 本机 UDS agent 配置（0600）
  archive.toml              # archive 原配置（0600）
  gw.toml                   # 旧单网关配置，保留作回滚
  shared/                   # cache/tq/tq_md/ctp/sim 等共享配置
run/
  agent.sock                # agent UDS
  agent/                    # agent state/config/log/flows（0700）
    state.json              # agent desired state（0600，含 CTP 凭证）
    gateways/*.toml         # 生成的网关配置（0600）
    logs/*.log              # 网关日志（0600）
    flows/                  # CTP flow 私有目录（0700）
  registry.json             # node 注册表（0600，不含 CTP 密码）
logs/
  manager_local_smoke/      # manager 模式本地综合测试报告
  live_soak/ ...            # 原有持续测试输出目录
```


### 1.4 本次本机部署与验证结果（2026-12-14）

已完成从旧单网关到本机多网关的切换并验证：

- 部署二进制 build-info：`2ab4a6c`（release，包含 `tqsdk-agent`）。
- 生效服务：`tqsdk-agent.service`、`tqsdk-node.service`、`tqsdk-archived.service` 全部 active。
- 旧 `tqsdk-gw.service` 已停止并禁用；旧单网关进程未运行，避免与 managed CTP 网关重复登录。
- 已创建并运行：`md-tq`（shared MD）、`ctp-simnow-td`（真实 SimNow CTP）、`sim-test-td`（本地 Sim TD）；账户 `default`、`sim-test` 均 ready。
- `scripts/manager_local_smoke.py`：`PASS=39 FAIL=0 WARN=0`，覆盖 admin 认证、共享行情、真实账户只读与结算单、Sim 账户下单/撤单/拒单、WebSocket、archive 状态以及临时 Sim 网关/账户动态创建、重启、删除。报告位于 `logs/manager_local_smoke/manager_local_smoke_20261214_231712.md`。
- 旧只读验收脚本在新 node 上兼容运行：`PASS=9 FAIL=0 WARN=0`，报告位于 `logs/live_acceptance/simnow_acceptance_20261214_231518.md`。
- 已实测重启恢复：
  - 重启 `tqsdk-node.service` 后从 `run/registry.json` 恢复两个账户与三个网关连接，约 2 秒内重新 ready，旧 `tqsdk-gw.service` 保持 inactive。
  - 重启 `tqsdk-agent.service` 后根据 `run/agent/state.json` 恢复三个 managed 网关子进程，node 自动重连并重新 ready。
- 权限与凭证隔离：`config/node.toml`、`config/agent.toml`、`run/registry.json`、`run/agent/state.json`、生成的网关配置/日志均为 `0600`；`run/agent`、`run/agent/gateways`、`run/agent/flows` 为 `0700`；检查确认 node 注册表不包含 CTP `password`/`auth_code`。
- 持续测试已在新架构上运行：`tqsdk-live-soak`（新文件 `ctp_session_20261214_231516.jsonl`，持续采样 ready=true）、`tqsdk-live-reconcile`、`tqsdk-live-infra`、`tqsdk-live-acceptance-readonly.timer`。旧日志文件保留未删除。
- 旧 `tqsdk-live-acceptance-orders.timer` 保持禁用（默认真实 SimNow 账户可用资金偏低，写路径改由 `sim-test` 的 manager smoke 覆盖）。

## 2. 新配置文件

仓库中提供了一整套可直接复制修改的示例：

| 仓库文件 | 用途 |
|---|---|
| `config/node.manager.toml.example` | manager 模式 node 配置：`[manager]`、`[admin]`、`[serve]`、本机 `[[hosts]]` |
| `config/agent.toml.example` | 本机 UDS agent 配置（文件内注释含远端 mTLS 示例） |
| `config/archive.toml.example` | archive 配置（含可选 `[archive.http.tls]`） |
| `config/manager/README.md` | admin API 本地创建顺序说明 |
| `config/manager/md-gateway.example.json` | managed TQ MD 网关请求体 |
| `config/manager/td-ctp-gateway.example.json` | managed CTP TD 网关请求体（占位符） |
| `config/manager/td-sim-gateway.example.json` | managed Sim TD 网关请求体 |
| `config/manager/account.example.json` | 绑定账户请求体 |
| `config/manager/host-remote-agent.example.json` | 添加远端 mTLS agent host 请求体 |
| `deploy/systemd/tqsdk-agent.service` | agent systemd 用户单元模板 |
| `deploy/systemd/tqsdk-node.service` | node 用户单元（不强制拉起 legacy `tqsdk-gw`；manager 模式仅需 agent/node/archived） |

### 2.1 本机 node 配置要点

见 `config/node.manager.toml.example`。关键项：

```toml
primary_account = "default"

[include]
files = ["shared/cache.toml"]

[manager]
enabled = true
registry_file = "run/registry.json"
controller_id = "node-local"
# 新部署可先留空，创建第一个 MD 网关后自动选为 shared_md_gateway
# shared_md_gateway = "md-tq"

[admin]
enabled = true
bind = "127.0.0.1"   # 必须 loopback；远程管理请用 SSH 隧道或 TLS 反向代理
port = 18084
token = "replace-with-admin-token"

[serve]
bind = "127.0.0.1"
port = 18081
# archive_url 默认 http://127.0.0.1:18093

[[hosts]]
id = "local"
socket = "run/agent.sock"
token = "replace-with-agent-token"
```

说明：

- `bind` 必须使用 loopback 地址；非 loopback admin bind 会在配置检查阶段报错。
- `admin.token` 与 agent `token` 必须不同，使用随机值并保持配置文件 `0600`。
- 新部署时 `registry_file` 尚不存在是正常的；node 启动后通过 admin API 创建网关和账户，注册表会自动持久化。
- 如果已有注册表，重启 node 会恢复 host/gateway/account，并探测 managed gateway 状态和端点。
- 旧的 `[[accounts]] id/ipc` 配置在 manager 模式下会报错，必须改为 `td_gateway` 或迁移到注册表。

### 2.2 本机 agent 配置要点

见 `config/agent.toml.example`：

```toml
[agent]
id = "local"
socket = "run/agent.sock"
token = "replace-with-agent-token"
state_dir = "run/agent"
gateway_bin = "bin/tqsdk-gw"
restart_delay_ms = 1000
```

生产部署建议使用绝对路径，避免不同进程工作目录不一致：

```toml
[agent]
id = "local"
socket = "/home/hnlcf/Applications/tqsdk/run/agent.sock"
token = "<随机 token>"
state_dir = "/home/hnlcf/Applications/tqsdk/run/agent"
gateway_bin = "/home/hnlcf/Applications/tqsdk/bin/tqsdk-gw"
restart_delay_ms = 1000
```

agent 行为：

- 启动时创建 `state_dir`（`0700`）并恢复 `state.json` 中记录的网关进程。
- 收到创建/更新网关请求时生成 `gateways/<id>.toml`（`0600`）、创建私有 flow 目录并启动 `tqsdk-gw`。
- 子进程异常退出时按 `restart_delay_ms` 自动重启，并累计 `restarts`。
- `DELETE /v1/gateways/{id}` 会停止子进程并删除生成配置（`state.json` 同步更新）。
- 状态、日志和 API 响应不会回显 CTP 密码/auth_code。

### 2.3 Archive 配置

原 `config/archive.toml` 可继续使用。跨机/HTTPS 场景参考 `config/archive.toml.example` 的 `[archive.http.tls]`；node 侧客户端 TLS 使用 `[serve.archive_tls]`：

```toml
[serve]
archive_url = "https://archive.internal:18093"
archive_token = "replace-with-archive-token"

[serve.archive_tls]
ca_file = "config/tls/ca.pem"
cert_file = "config/tls/node.pem"
key_file = "config/tls/node.key"
server_name = "archive.internal"
verify_peer = true
```

## 3. 部署与启动

### 3.1 构建与预检

```bash
cd /home/hnlcf/dev/tqsdk_cpp
./scripts/build_backend.sh --release --test --offline --jobs "$(nproc)"
./scripts/deploy_backend.sh --dry-run
```

产物在 `dist/backend/`，包含：`tqsdk-gw`、`tqsdk-agent`、`tqsdk-node`、`tqsdk-archived`、`tqsdk-archive-cli`。

### 3.2 从旧单网关迁移到本机多网关

以下步骤在部署机上执行，配置文件权限保持 `0600`、目录 `0700`：

1. 备份当前配置和运行状态：
   ```bash
   cd /home/hnlcf/Applications/tqsdk
   STAMP=$(date +%Y%m%d_%H%M%S)
   mkdir -p ".backups/config-$STAMP"
   chmod 700 ".backups/config-$STAMP"
   cp -a config/. ".backups/config-$STAMP/"
   ```
2. 停止旧的实时测试和旧单网关，避免两个进程同时登录同一个 CTP 账户：
   ```bash
   systemctl --user disable --now \
     tqsdk-live-soak.service tqsdk-live-reconcile.service tqsdk-live-infra.service
   systemctl --user disable --now \
     tqsdk-live-acceptance-readonly.timer tqsdk-live-acceptance-orders.timer \
     tqsdk-live-acceptance-orders.service tqsdk-live-acceptance-readonly.service 2>/dev/null || true
   systemctl --user stop tqsdk-gw.service
   systemctl --user disable tqsdk-gw.service
   ```
3. 写入新配置：
   - `config/agent.toml`：本机 UDS agent，使用绝对路径，生成随机 token。
   - `config/node.toml`：manager 模式；保留 `[include] files=["shared/cache.toml"]` 和 `[serve.ws]` 参数；填写随机 `[admin].token` 与 `[[hosts]] token`；`shared_md_gateway` 可先留空。
   - `config/archive.toml` 保持不变。
   - 检查所有新文件权限为 `0600`。
   - 注意：新 node systemd 单元不再通过 `Wants=tqsdk-gw.service` 拉起旧网关；legacy 部署需要单独 enable/start `tqsdk-gw.service`。
4. 部署二进制并安装 systemd 单元（不启动旧 `tqsdk-gw`）：
   ```bash
   cd /home/hnlcf/dev/tqsdk_cpp
   TQSDK_UNITS="tqsdk-agent.service tqsdk-node.service tqsdk-archived.service" \
     ./scripts/deploy_backend.sh --install-units
   ```
   `deploy_backend.sh` 会校验 node/agent/gateway 配置、备份当前 `bin/`/`lib/`、替换二进制、安装单元并重启上述三个服务；如果健康检查失败会自动回滚二进制。
5. 确认服务：
   ```bash
   systemctl --user enable --now tqsdk-agent.service
   systemctl --user is-active tqsdk-agent.service tqsdk-node.service tqsdk-archived.service
   ```
   此时 node 还没有账户，`/readyz` 暂时为 503 是正常的；继续下一步创建网关和账户。
6. 通过 admin API 创建共享 MD 网关、CTP TD 网关、Sim TD 网关和账户。CTP 凭证从部署机原 `config/shared/ctp.toml` 读取后通过 admin API 发给本机 agent；不要把密码写入 node 配置或注册表。
7. 等待账户 ready：
   ```bash
   curl -sS 'http://127.0.0.1:18081/readyz?account=default' | jq .
   curl -sS 'http://127.0.0.1:18081/readyz?account=sim-test' | jq .
   ```
8. 启动新的持续测试与 smoke 测试（见第 6 节）。

### 3.3 回滚到旧单网关

1. 停止新服务：`systemctl --user disable --now tqsdk-agent.service tqsdk-node.service`（archive 可保持运行或按需重启）。
2. 从 `.backups/config-<stamp>/` 恢复 `node.toml`、`gw.toml`、`agent.toml` 等配置。
3. 恢复旧二进制：使用部署脚本生成的 `.backups/<timestamp>/bin`、`lib`，或 checkout 旧提交重新构建。
4. 显式启动并启用 `tqsdk-gw.service`、`tqsdk-node.service`（legacy 模式下两个单元独立启用），确认 `/readyz`。
5. 注意：旧版本 node 使用 legacy 配置，不需要 `tqsdk-agent`；停止新 node 后再启动旧 CTP 网关，避免 CTP 重复登录。

## 4. 日常使用

### 4.1 认证与基础查询

```bash
export ADMIN_TOKEN=$(python3 -c 'import tomllib;print(tomllib.load(open("config/node.toml","rb"))["admin"]["token"])')
ADMIN=http://127.0.0.1:18084
NODE=http://127.0.0.1:18081

curl -fsS -H "x-tqsdk-admin-token: $ADMIN_TOKEN" $ADMIN/admin/status | jq .
curl -fsS -H "x-tqsdk-admin-token: $ADMIN_TOKEN" $ADMIN/admin/hosts | jq .
curl -fsS -H "x-tqsdk-admin-token: $ADMIN_TOKEN" $ADMIN/admin/gateways | jq .
curl -fsS -H "x-tqsdk-admin-token: $ADMIN_TOKEN" $ADMIN/admin/accounts | jq .
curl -fsS -H "x-tqsdk-admin-token: $ADMIN_TOKEN" $ADMIN/admin/archive/status | jq .
```

缺失或错误 admin token 返回 401；`/admin/healthz` 仅用于存活探测，不暴露业务状态。

### 4.2 查看单个账户

```bash
curl -fsS "$NODE/readyz?account=default" | jq .
curl -fsS "$NODE/account?account=default" | jq .
curl -fsS "$NODE/positions?account=default" | jq .
curl -fsS "$NODE/orders?account=default" | jq .
curl -fsS "$NODE/trades?account=default" | jq .
curl -fsS "$NODE/quote/SHFE.rb2701?account=default" | jq '{last_price,bid_price1,ask_price1}'
```

不传 `?account=` 时使用 `primary_account`（当前为 `default`），兼容旧调用。

### 4.3 新增/更新 CTP 交易网关和账户

1. 创建 managed CTP TD 网关（请求体参考 `config/manager/td-ctp-gateway.example.json`，真实密码只在部署机填写或由脚本注入）：

```bash
curl -fsS -H "x-tqsdk-admin-token: $ADMIN_TOKEN" \
  -H 'content-type: application/json' \
  -X POST $ADMIN/admin/gateways \
  -d '{
    "mode":"managed",
    "host":"local",
    "spec":{
      "id":"ctp-acct-b-td",
      "role":"td",
      "md_kind":"none",
      "td_kind":"ctp",
      "ctp":{
        "md_front":"tcp://...",
        "td_front":"tcp://...",
        "broker_id":"9999",
        "user_id":"<user_id>",
        "password":"<password>",
        "auth_code":"<auth_code>",
        "app_id":"simnow_client_test",
        "order_interval_ms":100
      }
    }
  }' | jq .
```

   - 省略 `controller_id` 时 node 自动填入自身 `controller_id`。
   - `flow_path` 省略时 agent 在私有 `state_dir/flows/<gateway-id>` 下自动创建。
   - 创建后可用 `GET $ADMIN/admin/gateways/ctp-acct-b-td` 查看 `state/pid/endpoint`。

2. 绑定账户：

```bash
curl -fsS -H "x-tqsdk-admin-token: $ADMIN_TOKEN" \
  -H 'content-type: application/json' \
  -X POST $ADMIN/admin/accounts \
  -d '{"id":"acct-b","td_gateway":"ctp-acct-b-td","label":"CTP B"}' | jq .
```

3. 等待并验证：

```bash
curl -fsS "$NODE/readyz?account=acct-b" | jq .
curl -fsS "$NODE/account?account=acct-b" | jq .
```

4. 更新已有 managed 网关配置：使用 `PUT /admin/gateways/{id}`（body 同上，spec.id 必须一致），node 会通知 agent 重写配置并重启子进程；连接会短暂断开后自动恢复。
5. 重启单个网关：`POST /admin/gateways/{id}/restart`。
6. 删除账户：`DELETE /admin/accounts/{id}?force=true`。有未成交委托或持仓时会拒绝，除非 `force=true`。
7. 删除网关：`DELETE /admin/gateways/{id}`。有账户引用时拒绝；共享 MD 网关需 `force=true`。删除 managed 网关会同时停止 agent 子进程并清理生成配置。

### 4.4 共享行情网关管理

- 首次创建 MD 网关时，如果注册表 `shared_md_gateway` 为空，会自动选中该网关并启动共享行情 runtime。
- 切换共享行情网关：

```bash
curl -fsS -H "x-tqsdk-admin-token: $ADMIN_TOKEN" \
  -H 'content-type: application/json' \
  -X PUT $ADMIN/admin/market-data \
  -d '{"gateway":"md-tq"}' | jq .
```

- 不支持的配置：每个账户单独覆盖 MD 网关（`md_gateway` 与 `shared_md_gateway` 不同会被拒绝）。
- managed MD 网关也是普通 agent 托管进程；共享 MD 网关不可在仍有引用时随意删除，需先切换或 `force=true`。

### 4.5 外部网关（不由 agent 托管）

外部网关适合已经有独立进程/服务管理的场景。网关配置中设置 `[gateway] id`（或让 `ipc.name` 与注册表 id 一致），并在 node 注册表中声明：

```bash
curl -fsS -H "x-tqsdk-admin-token: $ADMIN_TOKEN" \
  -H 'content-type: application/json' \
  -X POST $ADMIN/admin/gateways \
  -d '{
    "mode":"external",
    "id":"md-external",
    "role":"md",
    "endpoint":"tcp://127.0.0.1:14330",
    "data_tls":{"ca_file":"config/tls/ca.pem","cert_file":"config/tls/node.pem","key_file":"config/tls/node.key","server_name":"gateway.internal","verify_peer":true}
  }' | jq .
```

本机 UDS 外部网关使用 `"endpoint":"uds:///path/to/gateway.sock"`。非 loopback TCP 必须提供 TLS。

### 4.6 远端主机/Agent（后续具备跨机条件时）

1. 远端部署 `tqsdk-agent` 和 `tqsdk-gw`，配置 `[agent] bind="0.0.0.0:18443"` 与 `[agent.tls]`（CA、服务端证书、私钥、`require_client_cert=true`），启动 systemd 服务。
2. 在 node 上添加 Host（本机用 UDS；远端用 HTTPS+mTLS）：

```bash
curl -fsS -H "x-tqsdk-admin-token: $ADMIN_TOKEN" \
  -H 'content-type: application/json' \
  -X POST $ADMIN/admin/hosts \
  -d @config/manager/host-remote-agent.example.json | jq .
```

3. 远端 managed 网关的 `ipc` 使用 TCP+TLS（`advertise_host` 指向远端可达地址），node 的 Host 配置提供 `gateway_tls` 客户端证书。
4. 远端 CTP 密码只保存在远端 agent；node 只持有 `agent_tls`/`gateway_tls` 证书路径。
5. TLS 校验证书 SAN/`server_name`；错误网关 id、错误 controller id、第二台 node 抢占同一 TD 网关租约都会被拒绝。

### 4.7 结算单与查询

`default` 为真实 CTP 账户时：

```bash
curl -fsS "$NODE/settlement/confirm-status?account=default" | jq .
curl -fsS "$NODE/settlement?account=default&trading_day=20261214" | jq '{trading_day,broker_id,investor_id,content_len:(.content|length)}'
```

`sim-test` 等 Sim/TQ TD 网关不支持结算/转账服务，会返回明确错误，这是预期行为。

### 4.8 日志与状态文件

```bash
# 服务状态与日志
systemctl --user status tqsdk-agent tqsdk-node tqsdk-archived --no-pager
journalctl --user -u tqsdk-agent -n 100 --no-pager
journalctl --user -u tqsdk-node -n 100 --no-pager

# agent 状态/生成配置/子进程日志（注意：这些文件含敏感配置或日志，保持 0600）
ls -la run/agent
jq '{gateways: (.gateways|keys)}' run/agent/state.json
ls -la run/agent/gateways run/agent/logs
tail -n 100 run/agent/logs/md-tq.log
tail -n 100 run/agent/logs/ctp-simnow-td.log

# node 注册表（不含 CTP 密码）
jq '{shared_md_gateway,hosts:(.hosts|keys),gateways:(.gateways|keys),accounts:(.accounts|keys)}' run/registry.json
```

## 5. 安全与运维注意事项

- `config/node.toml`、`config/agent.toml`、`run/agent/` 必须保持 `0600`/`0700`；`run/agent/state.json` 和生成的网关配置包含 CTP 凭证。
- 不要把真实密码、auth_code、admin token、agent token 提交到仓库或写进文档/日志。
- admin API 仅监听 loopback；远程管理请使用 SSH 端口转发，或在前方加 TLS 反向代理和额外认证。
- 非 loopback 的远端 agent 必须启用 mTLS 并 `require_client_cert=true`；非 loopback 网关必须使用 TLS；非 loopback archive 必须 TLS+token。
- TD 网关同一时刻只允许一个 controller 持有租约；不要在 node 运行时让旧单网关再登录同一 CTP 账户。
- 修改 agent 配置或 `controller_id` 后需同步更新 node 配置并重启对应 node/agent；controller 不匹配时 TD 连接会被拒绝。
- 删除/更新网关前先确认账户和持仓；managed 网关删除会停止进程。
- agent 进程异常退出时其子网关进程可能被系统回收；恢复 agent 后会根据 `state.json` 自动拉起。如果出现孤儿进程，可先停止 agent 并清理该网关对应 pid，再启动 agent。
- 当前限制：无自动 CSR/ACME 证书签发；无反向 NAT 网关模式；无 per-account MD 覆盖；archive 仍保持独立 TQ tick collector，尚未消费 node 共享 MD 流。

## 6. 验证与测试

### 6.1 本地 manager 综合 smoke

部署并创建 `md-tq`、`ctp-simnow-td`、`sim-test-td` 及 `default`/`sim-test` 账户后运行：

```bash
cd /home/hnlcf/Applications/tqsdk
python3 /home/hnlcf/dev/tqsdk_cpp/scripts/manager_local_smoke.py \
  --node-config config/node.toml \
  --required-gateway md-tq \
  --required-gateway ctp-simnow-td \
  --required-gateway sim-test-td \
  --report-dir logs/manager_local_smoke
```

检查项：

- admin 无 token 401、有 token 可读状态/主机/网关/账户；
- `default` 和 `sim-test` 均 ready；
- 共享 MD 行情从两个账户都能查询到最新价；
- 两个账户余额隔离；
- `default` 真实账户只读检查：positions/orders/trades、结算单查询、结算确认状态；
- `sim-test` 本地 Sim 账户：远价限价单下单、订单存活、撤单、零数量拒单；
- WebSocket 通过 `?account=sim-test` 订阅并收到响应；
- `/admin/archive/status` 可访问 archive；
- 动态创建一个临时 Sim TD 网关和账户：等待 running/ready、校验余额、重启网关并恢复 ready、删除账户/网关并确认清理。默认账户从不用于下单。

报告输出到 `logs/manager_local_smoke/manager_local_smoke_<时间>.json|md`，有 FAIL 时脚本退出码非 0。

### 6.2 原有持续测试复用

新 node 的 API 与旧版本在 `default` 账户和默认端口上保持兼容，原有持续测试可重新启用：

```bash
systemctl --user enable --now tqsdk-live-soak.service tqsdk-live-reconcile.service tqsdk-live-infra.service
systemctl --user enable --now tqsdk-live-acceptance-readonly.timer
```

- `tqsdk-live-soak`：持续检查 `/readyz`、账户余额、持仓、订单，写入 `logs/live_soak/`。
- `tqsdk-live-reconcile`：定时 CTP 对账/快照。
- `tqsdk-live-infra`：node/archive/进程/磁盘巡检。
- `tqsdk-live-acceptance-readonly.timer`：交易日 09:05/21:05 只读验收（health/ready/account/positions/orders/trades/quote/WS/metrics）。
- 旧 `tqsdk-live-acceptance-orders.timer`：对默认真实 SimNow 账户下单，当前账户可用资金偏低会触发 `CTP:资金不足`；本地写路径测试改由 `sim-test` 账户的 manager smoke 承担，新部署中该 timer 保持禁用。
- 旧 `tqsdk-full-chain-smoke.timer` 会针对 legacy `gw.toml`/`tqsdk-gw.service`，在 manager 模式下保持禁用。

### 6.3 可选的定时 manager smoke

如希望每日开盘后自动跑一次本地多网关综合测试，可用单独用户单元调用

```bash
python3 /home/hnlcf/dev/tqsdk_cpp/scripts/manager_local_smoke.py \
  --node-config /home/hnlcf/Applications/tqsdk/config/node.toml \
  --report-dir /home/hnlcf/Applications/tqsdk/logs/manager_local_smoke
```

注意：脚本会创建并删除一个临时 `sim-dynamic-*` 本地 Sim 网关/账户，不会操作真实 CTP 账户下单。

## 7. 常见问题排查

| 现象 | 排查方向 |
|---|---|
| `/readyz` 503 且 `td` 未 ready | 检查 registry 账户绑定、`admin/gateways/{id}` 的 `state` 与 `last_error`、agent 日志、CTP 网关日志；确认旧 CTP 网关已停止，避免重复登录 |
| admin API 返回 401 | 请求头 `x-tqsdk-admin-token` 或 `Authorization: Bearer` 是否与 `config/node.toml` 一致；确认 `[admin].enabled=true` |
| admin API 无法启动（配置报错 loopback） | `[admin].bind` 必须是 `127.0.0.1`/`::1`/`localhost`；远程使用 SSH 隧道 |
| 创建 managed 网关报 agent 不可达 | `systemctl --user is-active tqsdk-agent`，确认 `run/agent.sock` 权限/路径与 node `[[hosts]] socket` 一致、token 相同 |
| 网关 `state=unreachable` | agent 进程未运行或 UDS/TLS 不通；先检查 agent 服务，再看 node 日志 |
| TD 连接被拒/租约冲突 | 另一个 node 或旧网关仍占用同 controller/网关；检查 `controller_id` 和旧 `tqsdk-gw` 进程；确认 `ps -ef | grep 'tqsdk-gw -c config/gw.toml'` 无旧单网关且 `systemctl --user is-active tqsdk-gw.service` 为 inactive |
| 共享行情无数据 | `GET /admin/status` 查看 `shared_md_gateway` 与 `md.connected/ready`；检查 MD 网关 `state`、TQ 网络/代理；调用 `/quote/<symbol>` 触发订阅 |
| CTP 网关循环重启 | 查看 `run/agent/logs/ctp-simnow-td.log`；常见为 front 地址、broker/user/password/auth_code、流文件目录权限、交易时段/结算确认 |
| 删除账户被拒 409 | 账户有挂单/持仓，先撤单平仓或明确使用 `?force=true`（仅确认风险后） |
| 删除网关被拒 409 | 仍有账户绑定或为共享 MD；先解绑/切换共享 MD，或必要时 `force=true` |
| 账户余额/行情错乱 | 核对 `/admin/accounts` 每个账户绑定的 `td_gateway`；确保一个账户一个 TD 网关，行情全部共享同一 MD |
| 配置校验失败 | 在部署目录运行 `bin/tqsdk-node -c config/node.toml --check-config`、`bin/tqsdk-agent -c config/agent.toml --check-config`、`bin/tqsdk-gw -c config/gw.toml --check-config` |
| 需要回滚 | 见 3.3 节；配置在 `.backups/config-*`，二进制在 `.backups/<stamp>/`，旧配置文件 `gw.toml` 保留 |

## 8. 相关文档

- `docs/REMOTE_GATEWAYS.md`：架构、协议、API 和限制的英文参考。
- `docs/BACKEND_ARCHITECTURE.md`：整体后端架构、部署、健康检查和限制。
- `config/manager/README.md`：admin API 创建示例。
- `scripts/manager_local_smoke.py`：本地 manager 模式综合测试脚本。
