# TqSdk.TableBench

10k 行表格数据层/虚拟窗口/AOT 基准，供 `board/docs/NATIVE_PERF.md` §7 复现。

```bash
cd board/native
dotnet run --project tools/TqSdk.TableBench -c Release -- \
  --rows 10000 --frames 600 --window 100 \
  --json artifacts/native-table-10k-aot.json \
  --csv artifacts/native-table-10k-aot.csv

dotnet publish tools/TqSdk.TableBench/TqSdk.TableBench.csproj \
  -c Release -r linux-x64 -p:TqSdkAot=true -o /tmp/tq_table_bench_aot
/tmp/tq_table_bench_aot/TqSdk.TableBench --rows 10000 --frames 600 \
  --json artifacts/native-table-10k-aot.json --csv artifacts/native-table-10k-aot.csv
```

指标：排序、600 帧虚拟滚动、CSV 导出、GC 分配、RSS。该工具不启动 Avalonia
窗口；真实 TableView 的滚动帧由 `spikes/TqSdk.TableSpike` 覆盖，二者不混报。
