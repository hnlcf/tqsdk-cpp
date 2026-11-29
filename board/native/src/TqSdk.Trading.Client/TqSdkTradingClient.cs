using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TqSdk.Contracts;
using TqSdk.MarketData.Client;

namespace TqSdk.Trading.Client;

public sealed class TqSdkTradingClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly TqSdkConnectionOptions _options;
    private readonly bool _ownsHttpClient;

    public TqSdkTradingClient(
        TqSdkConnectionOptions options,
        HttpClient? httpClient = null,
        bool ownsHttpClient = false)
    {
        _options = options;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _ownsHttpClient = ownsHttpClient || httpClient is null;
        if (!string.IsNullOrWhiteSpace(options.Token))
        {
            _http.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", options.Token);
        }
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<AccountsResponseDto> GetAccountsAsync(CancellationToken cancellationToken = default) =>
        await GetAsync("/accounts", ContractsJsonContext.Default.AccountsResponseDto, cancellationToken)
            .ConfigureAwait(false);

    public async Task<PortfolioResponseDto> GetPortfolioAsync(CancellationToken cancellationToken = default) =>
        await GetAsync("/portfolio", ContractsJsonContext.Default.PortfolioResponseDto, cancellationToken)
            .ConfigureAwait(false);

    public Task<AccountMutationResponseDto> CreateAccountAsync(
        AccountRegistrationRequestDto request,
        CancellationToken cancellationToken = default) =>
        PostJsonAsync(
            "/accounts",
            request,
            ContractsJsonContext.Default.AccountRegistrationRequestDto,
            ContractsJsonContext.Default.AccountMutationResponseDto,
            cancellationToken);

    public async Task<AccountMutationResponseDto> DeleteAccountAsync(
        string accountId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.DeleteAsync(
            BuildUri($"/accounts/{Uri.EscapeDataString(accountId)}"),
            cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync(
            response,
            ContractsJsonContext.Default.AccountMutationResponseDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<AccountSnapshotDto> GetAccountAsync(
        string? account = null,
        CancellationToken cancellationToken = default) =>
        await GetAsync(AccountPath("/account", account), ContractsJsonContext.Default.AccountSnapshotDto, cancellationToken)
            .ConfigureAwait(false);

    public async Task<TradingDataDto> GetTradingSnapshotAsync(
        string? account = null,
        CancellationToken cancellationToken = default) =>
        await GetAsync(AccountPath("/trading-snapshot", account), ContractsJsonContext.Default.TradingDataDto, cancellationToken)
            .ConfigureAwait(false);

    public async Task<IReadOnlyDictionary<string, PositionSnapshotDto>> GetPositionsAsync(
        string? account = null,
        CancellationToken cancellationToken = default) =>
        (await GetAsync(AccountPath("/positions", account), ContractsJsonContext.Default.TradingDataDto, cancellationToken)
            .ConfigureAwait(false)).Positions ?? new Dictionary<string, PositionSnapshotDto>();

    public async Task<IReadOnlyDictionary<string, OrderSnapshotDto>> GetOrdersAsync(
        string? account = null,
        CancellationToken cancellationToken = default) =>
        (await GetAsync(AccountPath("/orders", account), ContractsJsonContext.Default.TradingDataDto, cancellationToken)
            .ConfigureAwait(false)).Orders ?? new Dictionary<string, OrderSnapshotDto>();

    public async Task<IReadOnlyDictionary<string, TradeSnapshotDto>> GetTradesAsync(
        string? account = null,
        CancellationToken cancellationToken = default) =>
        (await GetAsync(AccountPath("/trades", account), ContractsJsonContext.Default.TradingDataDto, cancellationToken)
            .ConfigureAwait(false)).Trades ?? new Dictionary<string, TradeSnapshotDto>();

    public Task<TradingCommandResponseDto> InsertOrderAsync(
        InsertOrderRequestDto request,
        string? account = null,
        CancellationToken cancellationToken = default) =>
        PostJsonAsync(
            AccountPath("/order", account),
            request,
            ContractsJsonContext.Default.InsertOrderRequestDto,
            ContractsJsonContext.Default.TradingCommandResponseDto,
            cancellationToken);

    public Task<PreInsertCheckDto> PreInsertOrderAsync(
        InsertOrderRequestDto request,
        string? account = null,
        CancellationToken cancellationToken = default) =>
        PostJsonAsync(
            AccountPath("/pre-insert", account),
            request,
            ContractsJsonContext.Default.InsertOrderRequestDto,
            ContractsJsonContext.Default.PreInsertCheckDto,
            cancellationToken);

    public Task<TradingCommandResponseDto> CancelAllOrdersAsync(
        string? account = null,
        CancellationToken cancellationToken = default) =>
        PostJsonAsync(
            AccountPath("/orders/cancel-all", account),
            new FlattenRequestDto(),
            ContractsJsonContext.Default.FlattenRequestDto,
            ContractsJsonContext.Default.TradingCommandResponseDto,
            cancellationToken);

    public Task<TradingCommandResponseDto> FlattenPositionsAsync(
        string? symbol = null,
        string? account = null,
        CancellationToken cancellationToken = default) =>
        PostJsonAsync(
            AccountPath("/positions/flatten", account),
            new FlattenRequestDto { Symbol = string.IsNullOrWhiteSpace(symbol) ? null : symbol },
            ContractsJsonContext.Default.FlattenRequestDto,
            ContractsJsonContext.Default.TradingCommandResponseDto,
            cancellationToken);

    public Task<TradingCommandResponseDto> ReversePositionAsync(
        string symbol,
        string? account = null,
        CancellationToken cancellationToken = default) =>
        PostJsonAsync(
            AccountPath("/positions/reverse", account),
            new ReversePositionRequestDto { Symbol = symbol },
            ContractsJsonContext.Default.ReversePositionRequestDto,
            ContractsJsonContext.Default.TradingCommandResponseDto,
            cancellationToken);

    public Task<TradingCommandResponseDto> RollPositionAsync(
        string fromSymbol,
        string toSymbol,
        long volume,
        string? account = null,
        CancellationToken cancellationToken = default) =>
        PostJsonAsync(
            AccountPath("/positions/roll", account),
            new RollPositionRequestDto
            {
                FromSymbol = fromSymbol,
                ToSymbol = toSymbol,
                Volume = volume,
            },
            ContractsJsonContext.Default.RollPositionRequestDto,
            ContractsJsonContext.Default.TradingCommandResponseDto,
            cancellationToken);

    public Task<AlgoCreateResponseDto> SubmitAlgoAsync(
        AlgoOrderRequestDto request,
        string? account = null,
        CancellationToken cancellationToken = default) =>
        PostJsonAsync(
            AccountPath("/algo", account),
            request,
            ContractsJsonContext.Default.AlgoOrderRequestDto,
            ContractsJsonContext.Default.AlgoCreateResponseDto,
            cancellationToken);

    public Task<AlgoListResponseDto> GetAlgosAsync(
        string? account = null,
        CancellationToken cancellationToken = default) =>
        GetAsync(
            AccountPath("/algos", account),
            ContractsJsonContext.Default.AlgoListResponseDto,
            cancellationToken);

    public async Task<AlgoCancelResponseDto> CancelAlgoAsync(
        string taskId,
        string? account = null,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.DeleteAsync(
            BuildUri(AccountPath($"/algo/{Uri.EscapeDataString(taskId)}", account)),
            cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync(
            response,
            ContractsJsonContext.Default.AlgoCancelResponseDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<TradingCommandResponseDto> CancelOrderAsync(
        string orderId,
        string? account = null,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.DeleteAsync(
            BuildUri(AccountPath($"/order/{Uri.EscapeDataString(orderId)}", account)),
            cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync(
            response,
            ContractsJsonContext.Default.TradingCommandResponseDto,
            cancellationToken).ConfigureAwait(false);
    }


    public Task<SettlementDto> GetSettlementAsync(
        string? account,
        string tradingDay,
        CancellationToken cancellationToken = default) =>
        GetAsync(
            AppendQuery("/settlement", ("account", account), ("trading_day", tradingDay)),
            ContractsJsonContext.Default.SettlementDto,
            cancellationToken);

    public Task<SettlementConfirmStatusDto> GetSettlementConfirmStatusAsync(
        string? account,
        string tradingDay,
        CancellationToken cancellationToken = default) =>
        GetAsync(
            AppendQuery("/settlement/confirm-status", ("account", account), ("trading_day", tradingDay)),
            ContractsJsonContext.Default.SettlementConfirmStatusDto,
            cancellationToken);

    public Task<SettlementConfirmStatusDto> ConfirmSettlementAsync(
        string? account,
        string tradingDay,
        CancellationToken cancellationToken = default) =>
        PostJsonAsync(
            AccountPath("/settlement/confirm", account),
            new SettlementConfirmRequestDto { TradingDay = tradingDay },
            ContractsJsonContext.Default.SettlementConfirmRequestDto,
            ContractsJsonContext.Default.SettlementConfirmStatusDto,
            cancellationToken);

    public Task<TransferLimitsDto> GetTransferLimitsAsync(
        string? account,
        CancellationToken cancellationToken = default) =>
        GetAsync(
            AccountPath("/transfer/limits", account),
            ContractsJsonContext.Default.TransferLimitsDto,
            cancellationToken);

    public Task<TransferBanksResponseDto> GetTransferBanksAsync(
        string? account,
        CancellationToken cancellationToken = default) =>
        GetAsync(
            AccountPath("/transfer/banks", account),
            ContractsJsonContext.Default.TransferBanksResponseDto,
            cancellationToken);

    public Task<BankRegistrationResponseDto> GetBankRegistrationsAsync(
        string? account,
        string? bankId = null,
        CancellationToken cancellationToken = default) =>
        GetAsync(
            AppendQuery("/transfer/registration", ("account", account), ("bank_id", bankId)),
            ContractsJsonContext.Default.BankRegistrationResponseDto,
            cancellationToken);

    public Task<BankBalanceDto> QueryBankBalanceAsync(
        BankBalanceRequestDto request,
        string? account = null,
        CancellationToken cancellationToken = default) =>
        PostJsonAsync(
            AccountPath("/transfer/balance", account),
            request,
            ContractsJsonContext.Default.BankBalanceRequestDto,
            ContractsJsonContext.Default.BankBalanceDto,
            cancellationToken);

    public Task<TransferResultDto> SubmitTransferAsync(
        TransferRequestDto request,
        string? account = null,
        CancellationToken cancellationToken = default) =>
        PostJsonAsync(
            AccountPath("/transfer", account),
            request,
            ContractsJsonContext.Default.TransferRequestDto,
            ContractsJsonContext.Default.TransferResultDto,
            cancellationToken);

    public Task<TransferSerialResponseDto> GetTransferSerialAsync(
        string? account,
        string? bankId = null,
        CancellationToken cancellationToken = default) =>
        GetAsync(
            AppendQuery("/transfer/serial", ("account", account), ("bank_id", bankId)),
            ContractsJsonContext.Default.TransferSerialResponseDto,
            cancellationToken);
    private async Task<T> GetAsync<T>(
        string relative,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(BuildUri(relative), cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync(response, typeInfo, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TResponse> PostJsonAsync<TRequest, TResponse>(
        string relative,
        TRequest request,
        JsonTypeInfo<TRequest> requestTypeInfo,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(request, requestTypeInfo);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync(BuildUri(relative), content, cancellationToken)
            .ConfigureAwait(false);
        return await ReadJsonAsync(response, responseTypeInfo, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<T> ReadJsonAsync<T>(
        HttpResponseMessage response,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var message = document.RootElement.TryGetProperty("error", out var error)
                ? error.GetString()
                : response.ReasonPhrase;
            throw new TqSdkHttpException(response.StatusCode, message ?? "request failed");
        }

        var value = await JsonSerializer.DeserializeAsync(stream, typeInfo, cancellationToken)
            .ConfigureAwait(false);
        return value ?? throw new TqSdkHttpException(response.StatusCode, "empty trading response");
    }

    private Uri BuildUri(string relative)
    {
        var basePath = _options.BaseUri.AbsolutePath.TrimEnd('/');
        var queryIndex = relative.IndexOf('?', StringComparison.Ordinal);
        var path = queryIndex < 0 ? relative : relative[..queryIndex];
        var query = queryIndex < 0 ? "" : relative[(queryIndex + 1)..];
        return new UriBuilder(_options.BaseUri)
        {
            Path = $"{basePath}/{path.TrimStart('/')}",
            Query = query,
        }.Uri;
    }

    private static string AccountPath(string path, string? account) =>
        AppendQuery(path, ("account", account));

    /// <summary>只追加非空查询参数；敏感信息（密码）不得通过 URL 传递。</summary>
    private static string AppendQuery(string path, params (string Key, string? Value)[] pairs)
    {
        var query = pairs
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
            .Select(pair => $"{pair.Key}={Uri.EscapeDataString(pair.Value!)}")
            .ToArray();
        return query.Length == 0
            ? path
            : $"{path}{(path.Contains('?') ? '&' : '?')}{string.Join('&', query)}";
    }

    public void Dispose()
    {
        if (_ownsHttpClient) _http.Dispose();
    }
}
