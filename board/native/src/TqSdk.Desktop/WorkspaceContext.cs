using System.Collections.ObjectModel;
using TqSdk.Catalog;
using TqSdk.Chart.Core;
using TqSdk.Contracts;
using TqSdk.MarketData.Client;

namespace TqSdk.Desktop;

internal sealed class WorkspaceContext
{
    public required TerminalViewModel ViewModel { get; init; }
    public required ObservableCollection<WatchItem> Watchlist { get; init; }
    public required Func<ChartScene> SceneProvider { get; init; }
    public required Func<string> SymbolProvider { get; init; }
    public required Func<QuoteSnapshot?> QuoteProvider { get; init; }
    public required Func<string, QuoteSnapshot?> QuoteLookup { get; init; }
    public required Func<PositionSnapshotDto?> PositionProvider { get; init; }
    public required Func<AccountSnapshotDto?> AccountProvider { get; init; }
    public required Action<string, string> OpenSymbol { get; init; }
    public required Func<string, Task<InstrumentSearchResult?>> ResolveSymbol { get; init; }
    public required Func<InsertOrderRequestDto, Task<(bool Success, string Message)>> SubmitOrder { get; init; }
    public required Func<InsertOrderRequestDto, Task<PreInsertCheckDto>> PreflightOrder { get; init; }
    public required Func<string, Task<(bool Success, string Message)>> CancelOrder { get; init; }
    public required Func<Task<(bool Success, string Message)>> CancelAllOrders { get; init; }
    public required Func<string?, Task<(bool Success, string Message)>> FlattenPositions { get; init; }
    public required Func<string, Task<(bool Success, string Message)>> ReversePosition { get; init; }
    public required Func<RollPositionRequestDto, Task<(bool Success, string Message)>> RollPosition { get; init; }
}
