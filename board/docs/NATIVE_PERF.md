# 原生客户端性能基线

> 测试日期：2026-11-26；环境：Fedora 44 / KDE Wayland / .NET 10.0.15 / Avalonia 12.2。
> 机器为开发机（非专用压测机），数值仅用于同机版本对比，不作为跨机器 SLA。

## 1. 启动与内存：JIT vs NativeAOT

方法：同一 node（真实 TQ 行情 + sim 交易），同一 1400×900 窗口，深色主题；
每个构建跑 3 次，进程启动后 15s 读取 `/proc/<pid>/status` 的 `VmRSS`，取中位数。

| 指标 | Release JIT | NativeAOT | 提升 |
|---|---:|---:|---:|
| 进程启动→首条实时行情 | 3.19s | **0.364s** | 8.8× |
| 进程启动→顶层页面恢复 | 3.11s | **0.627s** | 5.0× |
| 稳态 RSS | 335.3 MB | **282.4 MB** | -15.8% |
| 发布体积 | ~几十 MB + runtime | 67 MB 单文件 | — |

原始三次结果：

```text
JIT: quote 3.437 / 3.192 / 3.130 s; pages 3.396 / 3.111 / 3.069 s; RSS 343280 / 343328 / 343404 KB
AOT: quote 0.364 / 0.364 / 0.344 s; pages 0.627 / 0.626 / 0.627 s; RSS 288784 / 289160 / 289284 KB
```

说明：

- 启动计时从 `Popen` 返回到日志出现 `first live quote` / `top-level pages restored`，
  包含 dotnet host / AOT 原生入口与窗口创建；轮询间隔 20ms。
- RSS 包含 Avalonia/Skia 图形资源、2,000 根 K 线、28,921 合约目录与交易表。
- AOT 首条行情早于页面恢复；JIT 相反（页面恢复先完成，首条行情随后）。
- 复现：按下面命令启动，轮询日志 marker 计时；RSS 用 `ps -o rss=` / `/proc/<pid>/status`
  读取。本轮使用临时 Python 轮询脚本，脚本未入库。

```bash
# AOT
TQSDK_NODE_URL=http://127.0.0.1:18091 TQSDK_THEME=dark TQSDK_LOG_FILE=/tmp/aot.log \
  /tmp/tq_aot_ind/TqSdk.Desktop
# JIT
dotnet build -c Release board/native/src/TqSdk.Desktop/TqSdk.Desktop.csproj
TQSDK_NODE_URL=http://127.0.0.1:18091 TQSDK_THEME=dark TQSDK_LOG_FILE=/tmp/jit.log \
  board/native/src/TqSdk.Desktop/bin/Release/net10.0/TqSdk.Desktop
```

## 2. 10,000 行虚拟表格

方法：`TqSdk.TableSpike` Release，TableView 模式，10,000 行持仓行，12,000 次批量更新，
16ms 平滑滚动，自动关闭；读取 `TABLE_SPIKE_METRICS` JSON。

| 指标 | 结果 |
|---|---:|
| 行数 | 10,000 |
| 更新次数 | 12,000 |
| 单批更新耗时 | 0.028 ms |
| 帧 p50 | 16.6 ms（约 60Hz） |
| 帧 p95 | 32.8 ms |
| 帧 p99 | 34.7 ms |
| 帧样本 | 240 |

复现：

```bash
cd board/native
dotnet build -c Release spikes/TqSdk.TableSpike/TqSdk.TableSpike.csproj
TQSDK_SPIKE_MODE=tableview TQSDK_SPIKE_ROWS=10000 TQSDK_SPIKE_UPDATES=1 \
TQSDK_SPIKE_SCROLL_MS=16 TQSDK_SPIKE_SMOOTH_SCROLL=1 TQSDK_SPIKE_AUTO_CLOSE_MS=12000 \
  ./spikes/TqSdk.TableSpike/bin/Release/net10.0/TqSdk.TableSpike
```

结论：10k 行下滚动仍能维持 60Hz 中位帧；p95 出现一次掉帧（32.8ms），
后续优化方向是静态图层缓存/减少每帧绘制对象分配，而不是继续优化行模型。

## 3. K 线绘制（已有测试基线）

来自 `TqSdk.Chart.Skia.Tests`（Debug，测试画布）：

| 场景 | 结果 |
|---|---:|
| 20,000 根总数据、180 根可见、4 pane | 首帧约 32ms，预热后 0.92–3.3ms |
| 20,000 根总数据、2,000 根可见、4 pane | 首帧约 36ms，预热后约 5.0ms |
| 真实 node：600 根、180 根可见、4 pane | UI 实测 1.62–3.29ms |

## 4. 1,000 quotes/s 端到端回放（B1）与 2 小时 soak（B2）

测试工具：`board/native/tools/TqSdk.ReplaySoak`。它按 node `/stream` 的 JSON
shape 合成 diff，经 `JsonDocument.Parse` → `MarketStreamProtocol.ParseQuotes` →
`QuoteBook.Apply`，每 250ms 采样并重建 ChartScene，60fps 用 Skia 渲染
1600×900、600 根 K 线、4 pane。不是真实网络/WS 收发，但覆盖解析、合并、
采样和绘制主路径。

### B2 2 小时结果（2026-11-29，开发机）

命令：

```bash
cd board/native
dotnet run --project tools/TqSdk.ReplaySoak -c Release -- \
  --seconds 7200 --warmup 10 --rate 1000 --symbols 20 \
  --report-seconds 60 \
  --json artifacts/native-replay-2h.json \
  --csv artifacts/native-replay-2h.csv
```

| 指标 | 结果 |
|---|---:|
| 运行时长 | 7,200s + 10s 预热 |
| 目标/实际速率 | 1,000 / **999.5 quotes/s** |
| 解析 quote 数 | 7,196,624（与输入一致） |
| 采样次数 | 28,800（250ms） |
| 绘制帧数 | 432,000（60fps） |
| 帧 p50 / p95 / p99 | **3.41 / 4.35 / 4.83 ms** |
| 最大帧 | 30.08 ms |
| 250ms 采样 p95 | 0.021 ms |
| RSS 基线→结束 | **99.8 → 103.8 MB（+4.04%）** |
| 句柄 | **67 → 67（+0）** |
| GC 堆 | 10.6 MB |
| 累计分配 | 22,952 MB（gen0 回收） |
| 单 quote 平均解析 | 16.7 µs |
| 结论 | **PASS** |

`Ok=true` 的判定条件：速率 ≥95%、帧 p95 ≤16.7ms、p99 ≤33ms、RSS 增长
≤30%、句柄增长 ≤200、解析 quote 数不少于输入。

### B1 短时 smoke

`--seconds 8 --warmup 2`：998.3 quotes/s，p50 1.25ms，p95 1.66ms，
p99 1.93ms，RSS 85.9→99.6MB（JIT/缓存预热期），句柄 +2。

## 5. 尚未完成

- 真实 WebSocket + 网络抖动/断线重连下的 1,000 ticks/s 回放（当前工具用
  同一 JSON 解析路径合成输入，不含网络栈）；
- 多显示器 + 不同缩放比例（1.0/1.25/1.5/2.0）下的窗口/布局/图表基线（B3）；
- AOT 下 10k 行表格与长时间滚动的独立数据（B5）；
- SKPicture 静态图层缓存（B4）。
