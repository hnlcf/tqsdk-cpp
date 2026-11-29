# 原生客户端性能基线

> 测试日期：B1/B2 为 2026-11-26，B3/B4/B5 为 2026-11-29；环境：Fedora 44 / KDE Wayland /
> .NET 10.0.15 / Avalonia 12.2。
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
1600×900、600 根 K 线、4 pane。ReplaySoak 本身不走真实网络，覆盖解析、
合并、采样和绘制主路径；真实本机 WebSocket 的欢迎帧、抖动推送、服务端断线
和指数退避重连由 `TqSdk.MarketData.Client.Tests.ReconnectIntegrationTests`
覆盖（1 秒内完成两段会话），但不做 1,000 quotes/s 的公网长稳。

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

## 5. 多显示器与高 DPI 缩放（B3，2026-11-29）

### 窗口工作区

`ScreenPlacementMath.Clamp` 改为选择与窗口交集面积最大的显示器工作区，而不是
“第一个有交集的屏幕”，因此跨屏窗口不会被错误拉回主屏；缩放比例只用于把
DIP 窗口尺寸换算成物理像素。测试覆盖副屏在左/上方、1.0/1.25/1.5/2.0、
仅剩 80px 可见、完全离屏居中，共 8 个用例通过。

> 当前开发机只有一块物理显示器；多显示器部分为纯坐标/工作区模型验证，
> 不代表已在真实双屏热插拔环境跑过。

### 图表缩放

同一逻辑 1600×900、600 根可见 K 线、4 pane，canvas 按 DPR 缩放，8 帧取
第 2 帧以后的中位数：

| DPR | 像素尺寸 | p50 | p95 | 非背景采样 |
|---:|---:|---:|---:|---:|
| 1.0 | 1600×900 | 2.34 ms | 9.58 ms | 179 |
| 1.25 | 2000×1125 | 3.58 ms | 3.79 ms | 175 |
| 1.5 | 2400×1350 | 3.94 ms | 4.07 ms | 170 |
| 2.0 | 3200×1800 | 5.18 ms | 5.60 ms | 169 |

复现：`dotnet test tests/TqSdk.Chart.Skia.Tests -c Release --filter RendersLogicalLayoutAtCommonDisplayScaling --logger "console;verbosity=detailed"`。

## 6. SKPicture 静态图层缓存（B4，2026-11-29）

`TqChartRenderer` 把背景、时间网格、pane 网格、标题、分隔线和时间轴录成
`SKPicture`，key 包含尺寸、主题、pane/series、可见区间价格范围；
十字光标、最新价标签、蜡烛/指标线仍在动态层绘制。最多缓存 4 个图层。

同一 1600×900、600 根可见、4 pane、120 帧测试：

| 模式 | p50 | 缓存命中 |
|---|---:|---:|
| 复用静态层 | **2.15 ms** | 29 |
| 每帧清空缓存 | 2.26 ms | 0 |

当前 600 根场景的提升约 5%，主要收益是避免重复构造网格/字体绘制命令；
当可见 K 线更多或窗口更大时收益更明显。静态图层缓存的正确性由
`StaticLayerIsReusedWhenOnlyCrosshairMovesAndInvalidatedWhenRangeChanges` 覆盖。

## 7. AOT 10k 行表格与长时间虚拟滚动（B5，2026-11-29）

独立工具 `board/native/tools/TqSdk.TableBench`：10,000 行、600 帧虚拟窗口
（100 行可见）、排序/CSV/滚动检查，NativeAOT 发布后运行：

| 指标 | NativeAOT |
|---|---:|
| 行数 | 10,000 |
| 虚拟滚动帧数 | 600 |
| 排序 10k 行 | 8.12 ms |
| 600 帧虚拟滚动总耗时 | 0.187 ms |
| 滚动帧 p50 / p95 / p99 | 0 / 0 / 0 ms（计时精度内） |
| 最大滚动帧 | 0.002 ms |
| CSV 导出 | 4.46 ms / 459,640 bytes |
| 累计分配 | 5.46 MB |
| RSS | 9.2 → 14.7 MB |
| 结论 | **PASS** |

复现：

```bash
cd board/native
dotnet publish tools/TqSdk.TableBench/TqSdk.TableBench.csproj \
  -c Release -r linux-x64 -p:TqSdkAot=true -o /tmp/tq_table_bench_aot
/tmp/tq_table_bench_aot/TqSdk.TableBench --rows 10000 --frames 600 \
  --json artifacts/native-table-10k-aot.json --csv artifacts/native-table-10k-aot.csv
```

说明：该基准覆盖表格数据层、排序、可见窗口切片和 CSV 导出；真实 Avalonia
TableView 的 GPU 滚动帧以 `TqSdk.TableSpike` 数据为准，不与本表混报。

### 真实 TableView + NativeAOT（2026-11-29 补充）

`TqSdk.TableSpike` 以 NativeAOT 发布（`PublishAot=true`，25MB ELF），切换
`TQSDK_SPIKE_MODE=tableview`，10,000 行、每 250ms 更新 250 行、16ms 定时
`ScrollIntoView`（步长 997），运行 12 秒后由线程池兜底自动关闭并落盘 metrics：

| 指标 | NativeAOT TableView |
|---|---:|
| 行数 / 更新次数 | 10,000 / 12,000 |
| 帧采样 | 240 帧 |
| 帧 p50 / p95 / p99 | **17.26 / 17.55 / 17.69 ms** |
| 最后滚动位置 | 4,909（5 次 × 997） |
| 单批 250 行更新 | 0.009 ms |
| 结论 | **PASS** |

复现：

```bash
cd board/native
dotnet publish spikes/TqSdk.TableSpike/TqSdk.TableSpike.csproj \
  -c Release -r linux-x64 -p:PublishAot=true -p:PublishTrimmed=true \
  -p:SuppressTrimAnalysisWarnings=true -p:SuppressAotAnalysisWarnings=true \
  -p:IlcTreatWarningsAsErrors=false -o /tmp/tq_spike_aot
WAYLAND_DISPLAY=wayland-1 TQSDK_SPIKE_MODE=tableview TQSDK_SPIKE_ROWS=10000 \
  TQSDK_SPIKE_UPDATES=1 TQSDK_SPIKE_SCROLL_MS=16 TQSDK_SPIKE_SCROLL_STEP=997 \
  TQSDK_SPIKE_AUTO_CLOSE_MS=12000 /tmp/tq_spike_aot/TqSdk.TableSpike
```

AOT 下 `DispatcherTimer` 的自动关闭曾偶发不触发，spike 已加线程池兜底；
JSON metrics 改为 `JsonSerializerContext` 源生成，避免 NativeAOT 反射序列化被禁用。

## 8. 尚未完成

- 公网真实 WebSocket + 网络抖动/断线重连下的 1,000 ticks/s 长稳回放；
  本机 WS 抖动/重连集成测试和短时 ReplaySoak 已通过，但不等同公网长稳；
- 真实双屏热插拔/混合 DPR 下的窗口与截图基线（B3 的坐标模型和图表缩放已完成，
  但当前机器没有第二块物理显示器）。
