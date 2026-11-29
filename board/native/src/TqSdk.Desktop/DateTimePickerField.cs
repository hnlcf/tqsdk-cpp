using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TqSdk.Ui;

namespace TqSdk.Desktop;

/// <summary>
/// 回测时间选择：日历 + 24 小时时间滚轮。日期留空表示“最早/最新”，
/// 避免用户手动输入格式出错的字符串。
/// </summary>
internal sealed class DateTimePickerField : UserControl
{
    private readonly CalendarDatePicker _date = new();
    private readonly TimePicker _time = new();
    private bool _updating;

    public DateTimePickerField(TimeSpan defaultTime)
    {
        DefaultTime = defaultTime;
        _date.SelectedDateFormat = CalendarDatePickerFormat.Short;
        _date.PlaceholderText = "选择日期";
        _date.Width = 132;
        _date.Background = AppTheme.Input;
        _date.Foreground = AppTheme.Text;
        _date.BorderBrush = AppTheme.Border;
        _time.ClockIdentifier = "24HourClock";
        _time.Width = 96;
        _time.Background = AppTheme.Input;
        _time.Foreground = AppTheme.Text;
        _time.BorderBrush = AppTheme.Border;
        _date.SelectedDateChanged += (_, _) => OnChanged();
        _time.SelectedTimeChanged += (_, _) => OnChanged();
        var clear = new Button
        {
            Content = "清除",
            Height = 26,
            Padding = new Thickness(7, 0),
            Background = AppTheme.Button,
            Foreground = AppTheme.Text,
            BorderBrush = AppTheme.Border,
        };
        clear.Click += (_, _) => Value = null;
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
        };
        row.Children.Add(_date);
        row.Children.Add(_time);
        row.Children.Add(clear);
        Content = row;
    }

    public TimeSpan DefaultTime { get; }

    public event Action? Changed;

    /// <summary>本地时间 Unix 毫秒；日期为空时返回 null。</summary>
    public long? Value
    {
        get
        {
            if (_date.SelectedDate is not { } selected) return null;
            var time = _time.SelectedTime ?? DefaultTime;
            var local = new DateTimeOffset(
                selected.Year,
                selected.Month,
                selected.Day,
                time.Hours,
                time.Minutes,
                time.Seconds,
                TimeZoneInfo.Local.GetUtcOffset(selected));
            return local.ToUnixTimeMilliseconds();
        }
        set
        {
            _updating = true;
            try
            {
                if (value is not { } timeMs)
                {
                    _date.SelectedDate = null;
                    _time.SelectedTime = null;
                    return;
                }
                var local = DateTimeOffset.FromUnixTimeMilliseconds(timeMs)
                    .ToOffset(TimeSpan.FromHours(8));
                _date.SelectedDate = local.Date;
                _time.SelectedTime = local.TimeOfDay;
            }
            finally
            {
                _updating = false;
            }
        }
    }

    private void OnChanged()
    {
        if (!_updating) Changed?.Invoke();
    }
}
