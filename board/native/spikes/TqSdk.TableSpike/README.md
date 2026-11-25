# TqSdk.TableSpike

原生虚拟表格选型 Spike，结论和实测数据见
[`board/docs/NATIVE_TABLE_SPIKE.md`](../../../docs/NATIVE_TABLE_SPIKE.md)。

运行：

```bash
cd board/native/spikes/TqSdk.TableSpike

# DataGrid / TableView 手动查看
TQSDK_SPIKE_MODE=tableview TQSDK_SPIKE_ROWS=10000 dotnet run

# 自动跑 10 秒并写 /tmp/tqsdk_table_spike_metrics.json
TQSDK_SPIKE_MODE=tableview \
TQSDK_SPIKE_ROWS=10000 \
TQSDK_SPIKE_UPDATES=1 \
TQSDK_SPIKE_AUTO_CLOSE_MS=10000 \
dotnet run
```

可选环境变量：

| 变量 | 说明 |
|---|---|
| `TQSDK_SPIKE_MODE` | `datagrid`（默认）或 `tableview` |
| `TQSDK_SPIKE_ROWS` | 行数，默认 10,000 |
| `TQSDK_SPIKE_UPDATES` | `0` 关闭 1,000 行/秒模拟更新 |
| `TQSDK_SPIKE_AUTO_CLOSE_MS` | 自动关闭并写指标 |
| `TQSDK_SPIKE_SCROLL_MS` | 滚动 timer 间隔；0 不滚动 |
| `TQSDK_SPIKE_SCROLL_STEP` | DataGrid 每次 `ScrollIntoView` 前进的行数 |
| `TQSDK_SPIKE_SMOOTH_SCROLL` | `1`：TableView 用 `IScrollable.Offset` 平滑滚动 |

注意：本 Spike 只用于验证控件能力，不是产品代码。
