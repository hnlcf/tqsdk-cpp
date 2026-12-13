# Fuzz / 边界输入测试

本项目不是以 libFuzzer 常驻方式跑 fuzz，而是把不可信输入的性质测试放进
常规 xUnit 测试门禁，固定随机种子、固定迭代次数，保证 CI 可重复、无外部依赖。

## 覆盖范围

| 模块 | 文件 | 输入 |
| --- | --- | --- |
| TIP1 帧 | `tests/TqSdk.IndicatorHost.Tests/FuzzTests.cs` | 随机字节、magic/version、header/payload 长度上界、截断流 |
| 指标二进制 payload | 同上 | 随机 parameter/bar/output payload 与 count 组合 |
| 插件清单/信任文件 | 同上 | 随机 JSON、空/超大/非法哈希、错误签名、allowlist 精确匹配 |
| compiler 输入 | 同上 | 随机 plugin id、缺失 DLL、非 `.dll`、路径穿越输出目录 |
| 策略 IPC JSON | `tests/TqSdk.StrategyHost.Tests/StrategyFuzzTests.cs` | 随机 JSON → `StrategyEvent`/`Decision`/`Descriptor[]` |
| descriptor 限制 | 同上 | 参数/合约数量、空 id、ApiVersion |
| 影子账户 | 同上 | 随机价格、NaN/Infinity/超大数量、Target/Open/Close 意图 |

## 通过标准

- 畸形帧/JSON/清单只能抛出受控异常（`InvalidDataException`、`JsonException`、
  `EndOfStreamException`/`IOException`），不得出现进程崩溃、未捕获异常或
  无界内存分配；
- 长度字段必须在分配前检查，例如 TIP1 header ≤ 1 MiB、帧 ≤ 8 MiB、
  bars ≤ 20,000、参数 ≤ 8、输出 ≤ 16；
- 信任策略严格模式必须 fail closed；哈希 allowlist 必须按完整 DLL SHA-256
  精确匹配；
- 影子账户在随机意图下权益/盈亏/手续费保持有限值。

## 运行

```bash
cd board/native
dotnet test TqSdk.Board.Native.slnx -c Release --filter 'Category!=Performance'
```

fuzz 测试属于默认测试集，CI 的 `native` / `native-windows` job 会执行。
