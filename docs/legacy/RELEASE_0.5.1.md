# TQSDK 0.5.1 Release Notes（CTP 结算单编码修复）

> 状态：**正式发布**。v0.5.0 的功能范围不变，本版为 CTP 结算单 UTF-8 修复。
> 使用 v0.5.0 时若结算单正文为 GB18030，查看结算单可能返回
> `[json.exception.type_error.316] invalid UTF-8 byte`；请升级到 v0.5.1。
> 完整功能列表见 [RELEASE_0.5.0.md](RELEASE_0.5.0.md)。

## 修复

- CTP 结算单正文按多条 `OnRspQrySettlementInfo` 回调返回，之前直接拼接原始
  `Content` 并按 JSON 字符串返回。CTP 的正文通常为 GB18030，遇到中文时
  node 的 `json::dump()` 抛 `type_error.316`，原生客户端只看到 500。
- 现在先按原始字节拼接所有分片，最后整体通过 iconv(GB18030 → UTF-8)
  转换；即使一个多字节字符恰好被分片截断也不会损坏。
- 同时转换 CTP 银行名称、客户名称、转账流水错误信息和错误回调文本，
  避免同类字段触发 JSON 编码异常。
- 新增回归测试：构造被拆到两个分片的 GBK “结算单”字节，验证最终结果为
  合法 UTF-8。

## 验证

- clean Release CTest：**453/453 通过**（2 个真实 TQ 网络用例按环境跳过）。
- Python ctypes：**21/21 通过**。
- Native 常规门禁：**305/305 通过**。
- 新增清算正文 GBK 分片转换测试；既有 CTP 回调、结算确认空记录、
  `bind=0.0.0.0` 本机账户 API 回归继续通过。

## 升级

- 后端 tar/rpm/deb 和 native 包均由 `v0.5.1` tag 的 release workflow 构建。
- 升级后重启 `tqsdk-gw` / `tqsdk-node` 和原生客户端，旧进程不会自动加载
  新的编码转换代码。
- 本版是 0.5.0 的 drop-in 修复，不改变 REST/WS 协议和配置格式。
