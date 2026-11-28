using System.Collections.ObjectModel;
using TqSdk.Catalog;
using TqSdk.Chart.Core;
using TqSdk.Contracts;
using TqSdk.MarketData.Client;

namespace TqSdk.Desktop;

/// <summary>
/// WorkspaceWindow 与主窗口之间的窄接口。工作区组件不直接持有 MainWindow，
/// 只通过这里提供的回调读写行情/交易/页面动作，便于替换和测试。
/// </summary>
internal sealed class WorkspaceContext
{
    public required TerminalViewModel ViewModel { get; init; }
    public required ObservableCollection<WatchItem> Watchlist { get; init; }
    public required WatchlistManager Watchlists { get; init; }
    public required Func<ChartScene> SceneProvider { get; init; }
    public required Func<string> SymbolProvider { get; init; }
    public required Func<QuoteSnapshot?> QuoteProvider { get; init; }
    public required Func<string, QuoteSnapshot?> QuoteLookup { get; init; }
    public required Func<PositionSnapshotDto?> PositionProvider { get; init; }
    public required Func<AccountSnapshotDto?> AccountProvider { get; init; }
    public required Action<string, string> OpenSymbol { get; init; }
    public required Func<string, Task<InstrumentSearchResult?>> ResolveSymbol { get; init; }
    public required Func<string, int, IReadOnlyList<InstrumentSearchResult>> SearchSymbols { get; init; }
    public required Action<int> StepPeriod { get; init; }
    public required Action<IReadOnlyList<double>> ResizeChartPanes { get; init; }
    public required Func<InsertOrderRequestDto, Task<(bool Success, string Message)>> SubmitOrder { get; init; }
    public required Func<InsertOrderRequestDto, Task<PreInsertCheckDto>> PreflightOrder { get; init; }
    public required Func<string, Task<(bool Success, string Message)>> CancelOrder { get; init; }
    public required Func<Task<(bool Success, string Message)>> CancelAllOrders { get; init; }
    public required Func<string?, Task<(bool Success, string Message)>> FlattenPositions { get; init; }
    public required Func<string, Task<(bool Success, string Message)>> ReversePosition { get; init; }
    public required Func<RollPositionRequestDto, Task<(bool Success, string Message)>> RollPosition { get; init; }
    public required Func<string, IReadOnlyList<InstrumentDto>> ContractsForRoll { get; init; }
    public required Func<AlgoOrderRequestDto, Task<(bool Success, string Message)>> SubmitAlgo { get; init; }
    public required Func<Task<AlgoListResponseDto>> ListAlgos { get; init; }
    public required Func<string, Task<(bool Success, string Message)>> CancelAlgo { get; init; }
    public required StrategyWorkbenchState Strategy { get; init; }
}
