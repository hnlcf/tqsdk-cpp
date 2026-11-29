# TqSdk.ReplaySoak

原生客户端行情/绘制长稳工具，覆盖 B1（1,000 quotes/s 端到端回放）和
B2（2 小时 RSS/句柄/帧时间 soak）。

它不启动真实 WebSocket，而是按 node `/stream` 的 JSON shape 合成 diff，
经过与 `MarketStreamClient.HandleMessage` 相同的
`JsonDocument.Parse` → `MarketStreamProtocol.ParseQuotes` → `QuoteBook.Apply`
路径；每 250ms 从 QuoteBook 采样并重建 ChartScene，60fps 用 Skia 渲染
1600×900、600 根 K 线、4 pane 图表。这样可以在无行情/无 GUI 的机器上
重复压测解析、合并和绘制主路径。

## 运行

```bash
cd board/native
dotnet run --project tools/TqSdk.ReplaySoak -c Release -- \
  --seconds 7200 --warmup 10 --rate 1000 --symbols 20 \
  --report-seconds 60 \
  --json artifacts/native-replay-2h.json \
  --csv artifacts/native-replay-2h.csv
```

参数：

| 参数 | 默认 | 说明 |
| --- | --- | --- |
| `--seconds` | 300 | 预热后的测试时长 |
| `--warmup` | 5 | 预热秒数（不计入统计） |
| `--rate` | 1000 | 合成 diff 速率 |
| `--symbols` | 20 | 合约数量 |
| `--fps` | 60 | 绘制频率 |
| `--width/--height` | 1600/900 | Skia 画布尺寸 |
| `--report-seconds` | 10 | CSV/控制台采样间隔 |
| `--json/--csv` | artifacts/... | 结果文件 |

## 通过标准

- 实际速率 ≥ 目标 95%；
- 绘制帧 p95 ≤ 16.7ms、p99 ≤ 33ms；
- 预热后 RSS 增长 ≤ 30%、句柄增长 ≤ 200；
- 解析出的 quote 数不少于输入条数。

结果 JSON 中 `Ok` 为总判定，CSV 可用于画 RSS/帧时间曲线。该工具只覆盖
客户端数据/绘制路径；真实网络抖动、WS 重连和 node 侧背压仍需 soak 环境。
