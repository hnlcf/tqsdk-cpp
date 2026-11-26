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
| 发布体积 | ~几十 MB + runtime | 66 MB 单文件 | — |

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

## 4. 尚未完成

- 1,000 ticks/s 端到端回放（WS 解析→QuoteBook→250ms UI 采样→绘制）；
- 2 小时长时间 soak 的 RSS/句柄/帧时间曲线；
- 多显示器 + 不同缩放比例（1.0/1.25/1.5/2.0）下的窗口/布局/图表基线；
- AOT 下 10k 行表格与长时间滚动的独立数据（当前 TableSpike 为 JIT Release）。
