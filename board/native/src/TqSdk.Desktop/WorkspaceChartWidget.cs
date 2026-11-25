using Avalonia.Controls;
using TqSdk.Chart.Avalonia;
using TqSdk.Chart.Core;

namespace TqSdk.Desktop;

internal sealed class WorkspaceChartWidget : UserControl
{
    private readonly TqChartControl _chart = new();

    public WorkspaceChartWidget()
    {
        Content = _chart;
    }

    public void SetScene(ChartScene scene) => _chart.SetScene(scene);

    public void ApplyTheme() => _chart.Palette = AppTheme.Chart;
}
