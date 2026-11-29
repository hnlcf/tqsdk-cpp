using Avalonia.Controls;
using TqSdk.Contracts;

namespace TqSdk.Desktop;

public partial class MainWindow
{
    private void MaybeRefreshTradingStatus()
    {
        if (_rest is null || _tradingStatusPolling) return;
        var now = DateTime.UtcNow;
        if (now < _nextTradingStatusPollUtc) return;
        _nextTradingStatusPollUtc = now.AddSeconds(15);
        _ = RefreshTradingStatusAsync();
    }

    private async Task RefreshTradingStatusAsync()
    {
        if (_rest is null) return;
        _tradingStatusPolling = true;
        try
        {
            _tradingStatus = await _rest.GetTradingStatusAsync(_options?.Account)
                .ConfigureAwait(true);
            if (_holidayStatus is null)
            {
                try
                {
                    _holidayStatus = await _rest.GetHolidayStatusAsync()
                        .ConfigureAwait(true);
                }
                catch
                {
                    // /holiday/status 可能未启用；交易状态仍可用。
                }
            }
        }
        catch
        {
            _tradingStatus = null;
            _nextTradingStatusPollUtc = DateTime.UtcNow.AddSeconds(30);
        }
        finally
        {
            _tradingStatusPolling = false;
        }
        var holiday = _holidayStatus is { } value
            ? $"交易日历 loaded={value.Loaded} dates={value.Dates} version={value.Version} source={value.Source}"
            : "交易日历状态不可用";
        ToolTip.SetTip(TradingStatusText, FormatTradingStatus() + "\n" + holiday);
    }

    private string FormatTradingStatus()
    {
        if (_tradingStatus is not { } status) return "交易状态 --";
        var phase = status.Phase switch
        {
            "open" => "交易中",
            "break" => "休市",
            "settlement" => "结算",
            "closed" => "休市",
            _ => status.Trading ? "交易中" : "休市",
        };
        var session = status.Session switch
        {
            "night" => "夜盘",
            "day" => "日盘",
            _ => "",
        };
        var day = string.IsNullOrWhiteSpace(status.TradingDay) ? "--" : status.TradingDay;
        return string.IsNullOrWhiteSpace(session)
            ? $"交易日 {day} · {phase}"
            : $"交易日 {day} · {phase} {session}";
    }
}
