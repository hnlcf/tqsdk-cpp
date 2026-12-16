# TQSDK OpenAPI 规范

统一 OpenAPI 3.1 规范覆盖 manager 模式下的全部对外与运维接口：

- Node 公共 HTTP API（`127.0.0.1:18081`）与 WebSocket `/stream`
- Web 控制台代理（`127.0.0.1:18085/api`）
- Node Admin API（`127.0.0.1:18084`，`x-tqsdk-admin-token` 或 Bearer）
- Gateway Agent API（本地 UDS `run/agent.sock` 或远端 HTTPS/mTLS `127.0.0.1:18443`）
- Archive HTTP(S) API（`127.0.0.1:18093`）
- WebSocket 帧协议（`x-tqsdk-websocket`，来自 `contracts/inventory/ws.json`）
- 内部 Gateway/Agent IPC 帧与服务（`x-tqsdk-ipc`，来自 `contracts/inventory/ipc.json`）

## 生成产物

- `tqsdk.openapi.json`：机器可读 JSON，供代码生成器/Postman/Apifox 导入
- `tqsdk.openapi.yaml`：同一规范的 YAML 版本，便于人工审阅
- `swagger-ui/`：随仓库内置的 Swagger UI 5.36.0 静态资源（`swagger-ui.css`、`swagger-ui-bundle.js`，Apache-2.0，附 `LICENSE`/`NOTICE`），供 `/docs` 离线加载
- `../../scripts/generate_openapi.py`：生成脚本（基于 frozen contract inventory + 内建 admin/agent/archive 路由定义）
- `../../scripts/test_openapi.py`：结构校验（路由覆盖、`$ref`、operationId、路径参数、security scheme）

重新生成：

```bash
python3 scripts/generate_openapi.py
python3 scripts/test_openapi.py -v
```

## 线上查看与调试

Node 已内嵌并由公共 API 直接提供：

```text
http://127.0.0.1:18081/openapi.json     # OpenAPI JSON
http://127.0.0.1:18081/openapi.yaml     # OpenAPI YAML
http://127.0.0.1:18081/docs             # Swagger UI（内置静态资源，离线可用；Try it out）
http://127.0.0.1:18085/api/openapi.json # 经 Web 控制台代理
```

也可以把 `docs/openapi/tqsdk.openapi.yaml` 直接导入 Swagger Editor、Postman、
Apifox、Insomnia 或 `openapi-generator` 生成其他语言客户端。

## 认证与账户作用域

- Node 公共 API：`serve.auth_token` 配置后支持 `Authorization: Bearer <token>` 或
  `x-tqsdk-token: <token>`；`/healthz`、`/docs`、`/docs/assets/*`、`/openapi.json`、`/openapi.yaml` 免认证。
- Node Admin API：`x-tqsdk-admin-token: <token>` 或 `Authorization: Bearer <token>`，
  token 来自 `admin.token`/`admin.token_file`（逐请求热读取）。
- Agent API：`x-tqsdk-agent-token` 或 Bearer；本地无 token 配置时放行；远端 mTLS 端点还需客户端证书。
- Archive API：`Authorization: Bearer <token>` 或裸 token（`Authorization: <token>`）。
- 账户作用域：多账户配置下传 `account=<id>`；单账户模式映射到主账户。
- 每个 operation 均带 `servers` 覆盖，Swagger UI 中 Try it out 会按服务端口发起请求。

## 备注

- Inventory 中冻结的 Node 公共路由自动生成（当前 55 条 frozen routes + `/capabilities`、
  `/openapi.*`、`/docs` 及 `/docs/assets/*`）。
- 兼容旧版 Node 公共 API 的 `response_fields` 保存在 `x-response-fields` 扩展和单条响应描述中。
- 内部 Gateway IPC 与 WebSocket 帧结构作为 extension 原样附带，方便其他语言实现协议客户端。
