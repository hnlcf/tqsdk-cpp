using Avalonia;
using TqSdk.Ui;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using TqSdk.Contracts;

namespace TqSdk.Desktop;

internal sealed class RollPositionWindow : Window
{
    private static IBrush TextBrush => AppTheme.Text;
    private static IBrush MutedBrush => AppTheme.Muted;
    private static IBrush AccentBrush => AppTheme.Accent;
    private static IBrush ErrorBrush => AppTheme.Up;
    private static IBrush PanelBrush => AppTheme.PanelAlt;

    private readonly string _fromSymbol;
    private readonly ComboBox _toSymbol;
    private readonly NumericUpDown _volume;
    private readonly TextBlock _error;

    private RollPositionWindow(string fromSymbol, long volume, IReadOnlyList<InstrumentDto> candidates)
    {
        _fromSymbol = fromSymbol;
        Title = "移仓";
        Width = 430;
        Height = 285;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = AppTheme.Surface;
        FontFamily = AppTheme.UiFontFamily;

        var ids = candidates
            .Select(item => item.InstrumentId)
            .Where(id => !string.IsNullOrWhiteSpace(id)
                         && !string.Equals(id, fromSymbol, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();
        _toSymbol = new ComboBox
        {
            ItemsSource = ids,
            SelectedIndex = ids.Length > 0 ? 0 : -1,
            PlaceholderText = "选择目标合约",
            FontFamily = AppTheme.UiFontFamily,
            FontSize = UiTokens.Fonts.Subtitle,
            Height = 30,
        };
        _volume = new NumericUpDown
        {
            Minimum = 1,
            Maximum = Math.Max(1, volume),
            Value = Math.Max(1, volume),
            Increment = 1,
            FormatString = "0",
            FontSize = UiTokens.Fonts.Subtitle,
            Height = 30,
        };
        _error = new TextBlock
        {
            FontSize = UiTokens.Fonts.Label,
            Foreground = ErrorBrush,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 30,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var from = new TextBlock
        {
            Text = fromSymbol,
            FontFamily = AppTheme.UiFontFamily,
            FontSize = UiTokens.Fonts.Section,
            Foreground = AccentBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var heading = new TextBlock
        {
            Text = "移仓 / ROLL",
            FontSize = UiTokens.Fonts.Body,
            FontWeight = FontWeight.SemiBold,
            Foreground = TextBrush,
        };
        var tip = new TextBlock
        {
            Text = "先平掉源合约持仓，再在目标合约建立同方向持仓。",
            FontSize = UiTokens.Fonts.Label,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap,
        };
        var form = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto"),
            RowSpacing = 8,
        };
        form.Children.Add(Field("源合约", from));
        var toField = Field("目标合约", _toSymbol);
        Grid.SetRow(toField, 1);
        form.Children.Add(toField);
        var volumeField = Field("手数", _volume);
        Grid.SetRow(volumeField, 2);
        form.Children.Add(volumeField);
        Grid.SetRow(_error, 3);
        form.Children.Add(_error);

        var cancel = new Button
        {
            Content = "取消",
            Height = 30,
            FontSize = UiTokens.Fonts.Body,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        var confirm = new Button
        {
            Content = "确认移仓",
            Height = 30,
            FontSize = UiTokens.Fonts.Body,
            Background = AccentBrush,
            Foreground = AppTheme.OnAccent,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        cancel.Click += (_, _) => Close(null);
        confirm.Click += (_, _) => Confirm();
        var buttons = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,8,110,8,110"),
            Margin = new Thickness(0, 6, 0, 0),
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        Grid.SetColumn(confirm, 4);

        var layout = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*,Auto"),
            RowSpacing = 10,
            Margin = new Thickness(18, 14, 18, 14),
        };
        layout.Children.Add(heading);
        var tipBlock = tip;
        Grid.SetRow(tipBlock, 1);
        layout.Children.Add(tipBlock);
        var formBlock = new Border
        {
            Background = PanelBrush,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 8, 10, 8),
            Child = form,
        };
        Grid.SetRow(formBlock, 2);
        layout.Children.Add(formBlock);
        var hint = new TextBlock
        {
            Text = "源合约与目标合约不能相同；手数不能超过源合约持仓。",
            FontSize = UiTokens.Fonts.Caption,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap,
        };
        Grid.SetRow(hint, 3);
        layout.Children.Add(hint);
        Grid.SetRow(buttons, 5);
        layout.Children.Add(buttons);
        Content = layout;

        KeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter) Confirm();
            if (args.Key == Key.Escape) Close(null);
        };
        Opened += (_, _) => _toSymbol.Focus();
    }

    public static Task<RollPositionRequestDto?> ShowAsync(
        Window owner,
        string fromSymbol,
        long volume,
        IReadOnlyList<InstrumentDto> candidates) =>
        new RollPositionWindow(fromSymbol, volume, candidates).ShowDialog<RollPositionRequestDto?>(owner);

    private void Confirm()
    {
        var to = _toSymbol.SelectedItem as string ?? "";
        if (to.Length == 0)
        {
            _error.Text = "请选择目标合约";
            return;
        }
        if (string.Equals(to, _fromSymbol, StringComparison.OrdinalIgnoreCase))
        {
            _error.Text = "目标合约不能与源合约相同";
            return;
        }
        var volume = (long)(_volume.Value ?? 0);
        if (volume <= 0)
        {
            _error.Text = "手数必须大于 0";
            return;
        }
        Close(new RollPositionRequestDto
        {
            FromSymbol = _fromSymbol,
            ToSymbol = to,
            Volume = volume,
        });
    }

    private static Control Field(string label, Control input)
    {
        var caption = new TextBlock
        {
            Text = label,
            FontSize = UiTokens.Fonts.Label,
            Foreground = MutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Width = 58,
        };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("58,*") };
        row.Children.Add(caption);
        row.Children.Add(input);
        Grid.SetColumn(input, 1);
        return row;
    }
}
