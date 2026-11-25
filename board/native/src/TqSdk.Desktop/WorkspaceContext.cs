using System.Collections.ObjectModel;
using TqSdk.Chart.Core;

namespace TqSdk.Desktop;

internal sealed class WorkspaceContext
{
    public required TerminalViewModel ViewModel { get; init; }
    public required ObservableCollection<WatchItem> Watchlist { get; init; }
    public required Func<ChartScene> SceneProvider { get; init; }
    public required Func<string> SymbolProvider { get; init; }
    public required Action<string, string> OpenSymbol { get; init; }
    public required Func<string, double, long, string, Task<(bool Success, string Message)>> SubmitOrder { get; init; }
    public required Func<string, Task<(bool Success, string Message)>> CancelOrder { get; init; }
}
