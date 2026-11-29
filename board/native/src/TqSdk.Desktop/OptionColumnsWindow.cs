using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using TqSdk.Ui;

namespace TqSdk.Desktop;

internal sealed record OptionColumnSelection(
    List<string> Order,
    List<string> Hidden,
    bool Compact);

/// <summary>T 型报价列设置：可见性、顺序和紧凑行高。</summary>
internal sealed class OptionColumnsWindow : Window
{
    private readonly List<(string Key, bool Visible)> _columns;
    private readonly StackPanel _list = new() { Spacing = 2 };
    private readonly CheckBox _compact = new() { Content = "紧凑行高" };
    private readonly TextBlock _hint = new()
    {
        Foreground = AppTheme.Muted,
        FontSize = UiTokens.Fonts.Caption,
    };
    private string? _selectedKey;

    private OptionColumnsWindow(
        IReadOnlyList<string> order,
        IReadOnlyCollection<string> hidden,
        bool compact)
    {
        _columns = order
            .Select(key => (key, Visible: !hidden.Contains(key)))
            .ToList();
        Title = "期权链列设置";
        Width = 430;
        Height = 560;
        MinWidth = 380;
        MinHeight = 460;
        Background = AppTheme.Background;
        FontFamily = AppTheme.UiFontFamily;
        FontSize = UiTokens.Fonts.Body;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _compact.IsChecked = compact;
        _compact.FontSize = UiTokens.Fonts.Label;

        var up = new Button
        {
            Content = "上移",
            Height = 28,
            Padding = new Thickness(12, 0),
        };
        var down = new Button
        {
            Content = "下移",
            Height = 28,
            Padding = new Thickness(12, 0),
        };
        var ok = new Button
        {
            Content = "确定",
            Height = 28,
            Padding = new Thickness(16, 0),
        };
        var cancel = new Button
        {
            Content = "取消",
            Height = 28,
            Padding = new Thickness(16, 0),
        };
        up.Click += (_, _) => Move(-1);
        down.Click += (_, _) => Move(1);
        ok.Click += (_, _) => Commit();
        cancel.Click += (_, _) => Close(null);

        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { up, down, _compact },
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, ok },
        };
        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"),
            Margin = new Thickness(12),
        };
        root.Children.Add(new TextBlock
        {
            Text = "勾选显示列；上移/下移调整 CALL 侧顺序，PUT 侧自动镜像。",
            Foreground = AppTheme.Muted,
            FontSize = UiTokens.Fonts.Caption,
            TextWrapping = TextWrapping.Wrap,
        });
        var scroll = new ScrollViewer { Content = _list };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        Grid.SetRow(toolbar, 2);
        root.Children.Add(toolbar);
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        footer.Children.Add(_hint);
        Grid.SetColumn(buttons, 1);
        footer.Children.Add(buttons);
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);
        Content = root;
        RebuildList();
    }

    public static Task<OptionColumnSelection?> ShowAsync(
        Window owner,
        IReadOnlyList<string> order,
        IReadOnlyCollection<string> hidden,
        bool compact) =>
        new OptionColumnsWindow(order, hidden, compact).ShowDialog<OptionColumnSelection?>(owner);

    private void RebuildList()
    {
        _list.Children.Clear();
        for (var index = 0; index < _columns.Count; index++)
        {
            var (key, visible) = _columns[index];
            var check = new CheckBox
            {
                Content = OptionTQuoteControl.LabelFor(key),
                IsChecked = visible,
                FontSize = UiTokens.Fonts.Label,
                VerticalAlignment = VerticalAlignment.Center,
            };
            check.IsCheckedChanged += (_, _) =>
            {
                _columns[index] = (key, check.IsChecked == true);
            };
            var row = new Border
            {
                Padding = new Thickness(8, 5),
                Background = string.Equals(_selectedKey, key, StringComparison.Ordinal)
                    ? AppTheme.PanelAlt
                    : Brushes.Transparent,
                Child = check,
            };
            row.PointerPressed += (_, args) =>
            {
                _selectedKey = key;
                RebuildList();
                args.Handled = true;
            };
            _list.Children.Add(row);
        }
    }

    private void Move(int delta)
    {
        if (_selectedKey is null) return;
        var index = _columns.FindIndex(item =>
            string.Equals(item.Key, _selectedKey, StringComparison.Ordinal));
        var target = index + delta;
        if (index < 0 || target < 0 || target >= _columns.Count) return;
        (_columns[index], _columns[target]) = (_columns[target], _columns[index]);
        RebuildList();
    }

    private void Commit()
    {
        if (_columns.All(item => !item.Visible))
        {
            _hint.Text = "至少保留一列";
            _hint.Foreground = AppTheme.Down;
            return;
        }
        Close(new OptionColumnSelection(
            _columns.Select(item => item.Key).ToList(),
            _columns.Where(item => !item.Visible).Select(item => item.Key).ToList(),
            _compact.IsChecked == true));
    }
}
