# TqSdk.WorkspaceSpike

验证原生自定义工作区/组件布局的可行性。使用 **Dock.Avalonia 12.2.0**，与当前 Avalonia 12.2.0 对齐。

## 已验证

- `DockControl` + `DockFluentTheme` 正常启动；
- 三栏布局：左侧自选、中央图表、右侧下单、底部持仓/委托/成交标签页；
- 自绘 `TqChartControl` 可以直接作为 Dock 文档内容，不被 Dock 视图层破坏；
- 拖动分割条、标签页、组件标题栏由 Dock 提供；
- “添加组件”会新增图表文档；
- 布局可用 `AvaloniaDockSerializer` 序列化为 JSON，再反序列化恢复结构；
- 自测：

```bash
dotnet run --project spikes/TqSdk.WorkspaceSpike -- --selftest
# workspace_selftest_ok widgets=13 bytes=13696
```

## 选型结论

- 生产使用 `Dock.Model.Mvvm` + `ContextLocator`/DataTemplate，业务组件只暴露 ViewModel，避免把 Avalonia 控件树序列化进布局；
- `Dock.Model.Avalonia` 的控件模型带 `Resources` 等 Avalonia 属性，使用默认 `DockSerializer` 反序列化会失败；
  布局持久化必须使用 `Dock.Model.Avalonia.Json.AvaloniaDockSerializer`，生产更适合 Mvvm 模型；
- Dock 负责拖拽、分割、标签页、浮动窗口；页面管理、组件目录、默认模板和布局迁移由 `TqSdk.Workspace` 自己做。

## 未包含

- 真实 node/交易数据接入；spike 只证明布局和自绘图表兼容。
- 多页面管理、页面重命名/复制、组件面板搜索、布局版本迁移。
- 浮动窗口多显示器边界修复。
