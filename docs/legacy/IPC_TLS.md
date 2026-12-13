# IPC 传输安全（TCP TLS / mTLS）

IPC 支持 UDS 和 TCP。UDS 只用于同机，TCP 用于跨机。

## 1. 规则

| 传输 | 场景 | 安全要求 |
|---|---|---|
| UDS | 同机 | socket 目录 0700、文件权限 0600、同用户 |
| TCP loopback | 本机开发/测试 | 允许明文，默认配置就是这种 |
| TCP 非 loopback | 跨机 | **必须启用 TLS + 客户端证书（mTLS）** |

配置加载器会拒绝：

```text
tcp_host 不是 127.0.0.1 / ::1 / localhost
且 [ipc.tls].enabled = false
```

因此不会因为误配 `0.0.0.0` 或内网 IP 而静默暴露交易网关。

## 2. 编码

默认 IPC 编码为 MessagePack：

```toml
[ipc]
encoding = "msgpack"
```

JSON 仍可显式配置用于调试。TLS 与 MessagePack 相互独立：TLS 保护 transport，
MessagePack 改变 payload 编码。

## 3. mTLS 配置

一个 IPC 组同时被 gw 和 node 读取；证书身份按角色分开，避免把 node 私钥放到 gw：

```toml
[ipc]
name = "gw-a"
transport = "tcp"
tcp_host = "10.20.0.10"
tcp_port = 14330
encoding = "msgpack"

[ipc.tls]
enabled = true
ca_file = "/etc/tqsdk/pki/ca.pem"
server_name = "gw-a.internal"
verify_peer = true
require_client_cert = true
min_version = "1.3"

[ipc.tls.gateway]
cert_file = "/etc/tqsdk/pki/gw-a.crt"
key_file = "/etc/tqsdk/pki/gw-a.key"

[ipc.tls.node]
cert_file = "/etc/tqsdk/pki/node-a.crt"
key_file = "/etc/tqsdk/pki/node-a.key"
```

- gw 使用 `gateway` 身份并强制校验 node 客户端证书；
- node 使用 `node` 身份并校验 gw 的证书和 `server_name`；
- 私钥文件权限应为 `0600`，不要提交；
- 生产环境优先 TLS 1.3；若旧环境必须兼容可设 `min_version = "1.2"`；
- 证书 SAN 必须包含 `server_name` 或实际主机名。

## 4. 生成测试证书

只用于本地验证：

```bash
mkdir -p /tmp/tqsdk-pki
cd /tmp/tqsdk-pki

openssl req -x509 -newkey rsa:2048 -nodes \
  -keyout ca.key -out ca.crt -subj /CN=tqsdk-test-ca -days 1

cat > server.ext <<'EOT'
subjectAltName=DNS:localhost,IP:127.0.0.1
extendedKeyUsage=serverAuth
EOT
openssl req -newkey rsa:2048 -nodes -keyout server.key -out server.csr \
  -subj /CN=localhost
openssl x509 -req -in server.csr -CA ca.crt -CAkey ca.key \
  -CAcreateserial -out server.crt -days 1 -sha256 -extfile server.ext

cat > client.ext <<'EOT'
extendedKeyUsage=clientAuth
EOT
openssl req -newkey rsa:2048 -nodes -keyout client.key -out client.csr \
  -subj /CN=node-a
openssl x509 -req -in client.csr -CA ca.crt -CAkey ca.key \
  -CAcreateserial -out client.crt -days 1 -sha256 -extfile client.ext
```

不要把测试 CA 或私钥放入仓库。

## 5. 身份与授权

mTLS 只证明“这是哪个 node”，不自动决定权限。生产还应：

- 按证书 CN/SAN 绑定允许的 account；
- 只允许可信 node 调用 `auth` 服务；
- 限制下单/撤单账户；
- 记录 TLS 握手失败和越权请求；
- 限制连接数、请求频率和最大帧大小；
- 定期轮换证书并监控到期时间。

当前 auth service 会向已认证 node 提供只读 Bearer 快照，因此不要把 node 证书
签发给不可信机器。

## 6. 测试

```bash
ctest --test-dir build-ui -R 'TlsChannelTest|NonLoopbackTcpRequiresTls|ParsesMutualTlsConfig'
```

`TlsChannelTest.MutualTlsFrameRoundtrip` 使用临时生成的 CA/server/client 证书，
验证 mTLS 握手、MessagePack 帧收发和双向证书校验。
