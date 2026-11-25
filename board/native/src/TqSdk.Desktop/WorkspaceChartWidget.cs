using Avalonia.Controls;
using TqSdk.Chart.Avalonia;
using TqSdk.Chart.Core;

namespace TqSdk.Desktop;

internal sealed class WorkspaceChartWidget : UserControl
{
    private readonly TqChartControl _chart = new();

    public WorkspaceChartWidget()
    {
        _chart.PaneResizeRequested += (_, args) => PaneResizeRequested?.Invoke(this, args);
        _chart.PeriodStepRequested += (_, direction) => PeriodStepRequested?.Invoke(this, direction);
        Content = _chart;
    }

    public event EventHandler<ChartPaneResizeEventArgs>? PaneResizeRequested;
    public event EventHandler<int>? PeriodStepRequested;

    public void SetScene(ChartScene scene) => _chart.SetScene(scene);

    public void ApplyTheme() => _chart.Palette = AppTheme.Chart;
}
