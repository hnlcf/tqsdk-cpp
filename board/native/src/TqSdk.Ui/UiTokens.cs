namespace TqSdk.Ui;

/// <summary>
/// 客户端初始样式与布局的唯一入口。
///
/// - 字体：字号阶梯与字体族
/// - 尺寸：窗口、控件、表格、页签高度
/// - 颜色：深/浅两套调色板（AppTheme 只负责把颜色灌进共享画刷）
/// - 初始布局：交易首页、右栏面板比例、期权页初始比例
///
/// 修改默认外观时优先改这里；页面结构本身仍由 XAML / InitialLayouts 描述。
/// </summary>
public static class UiTokens
{
    public static class Fonts
    {
        public const double Micro = 11;
        public const double Caption = 12;
        public const double Label = 12.5;
        public const double Body = 13;
        public const double Subtitle = 14;
        public const double Section = 15;
        public const double Title = 18;
        public const double Price = 22;
    }

    public static class Sizes
    {
        public const double WindowWidth = 1600;
        public const double WindowHeight = 980;
        public const double WindowMinWidth = 1180;
        public const double WindowMinHeight = 720;
        public const double ControlHeight = 28;
        public const double SmallControlHeight = 24;
        public const double TableRowHeight = 32;
        public const double TableHeaderHeight = 30;
        public const double TabHeight = 32;
        public const double ToolbarHeight = 46;
        public const double SplitterSize = 4;
        public const double PanelPadding = 6;
    }

    public static class OptionsPage
    {
        public const double TopRatio = 0.6;
        /// <summary>0 表示按 T 型报价:payoff = 3:1 自动分配；用户拖拽后保存为固定像素。</summary>
        public const double PayoffWidth = 0;
        public const double PayoffMinWidth = 240;
        public const double PayoffMaxWidth = 1600;
        /// <summary>T 型报价宽度 / payoff 面板宽度。</summary>
        public const double QuoteToPayoffRatio = 3;
        /// <summary>手动拖动时保底给 T 型报价的宽度，避免数据列被挤到不可读。</summary>
        public const double MinQuoteWidth = 840;
        public const double ChartRatio = 0.5;
        public const int PeriodIndex = 0;
        public const double PayoffRange = 20;
        public const double PayoffIv = 20;
        public const double PayoffDays = 30;
    }

    public static class Layout
    {
        public const string MainTradePageId = "main-trade-v3";
        public const string TradeRightPageId = "trade-right";
    }

    public static class Indicators
    {
        /// <summary>指标输出颜色选择器中的经典色；顺序按常见色谱排列。</summary>
        public static readonly UiColorToken[] Palette =
        [
            new("赤", "#e53935"),
            new("橙", "#fb8c00"),
            new("黄", "#f0b90b"),
            new("绿", "#43a047"),
            new("青", "#00bcd4"),
            new("蓝", "#2563eb"),
            new("靛", "#4f46e5"),
            new("紫", "#8e24aa"),
            new("粉", "#ec407a"),
            new("白", "#ffffff"),
            new("灰", "#9fb2c5"),
            new("黑", "#000000"),
        ];

        public static string EmaFast(bool light) => light ? "#a76100" : "#f0b90b";
        public static string EmaSlow(bool light) => light ? "#2563eb" : "#53b7ff";
        public static string Oscillator(bool light) => light ? "#7c3aed" : "#a78bfa";
        public static string Band(bool light) => light ? "#7c8a9a" : "#7f909f";
        public static string MacdDif(bool light) => light ? "#a76100" : "#f0b90b";
        public static string MacdDea(bool light) => light ? "#2563eb" : "#53b7ff";
        public static string IntradayAverage(bool light) => light ? "#a76100" : "#f0b90b";
        public static string AtrLine(bool light) => light ? "#7c3aed" : "#a78bfa";
    }

    public static readonly UiPalette Dark = new(
        Background: "#0a1118",
        Surface: "#0d1620",
        Panel: "#0c141d",
        PanelAlt: "#151c25",
        Header: "#101a24",
        HeaderActive: "#142235",
        RowHover: "#12202e",
        Border: "#1b2b3a",
        BorderStrong: "#26384a",
        Text: "#d8e1ea",
        Muted: "#9fb2c5",
        Subtle: "#697887",
        Accent: "#4f8cff",
        Gold: "#f0b90b",
        Up: "#f6465d",
        Down: "#0ecb81",
        Button: "#172432",
        ButtonHover: "#213447",
        Input: "#0c141d",
        GridLine: "#182430",
        PanelSeparator: "#5a1f24",
        ChartBackground: "#0a1118",
        ChartPanel: "#0d1620",
        ChartGrid: "#182430",
        ChartBorder: "#22303d",
        ChartText: "#d8e1ea",
        ChartMuted: "#7f909f",
        ChartUp: "#f6465d",
        ChartDown: "#00f1f1",
        ChartCrosshair: "#9fb2c5",
        ChartCrosshairLabel: "#26384a",
        ChartAccent: "#4f8cff",
        ChartLastPrice: "#c8d2dd");

    public static readonly UiPalette Light = new(
        Background: "#f3f6fa",
        Surface: "#ffffff",
        Panel: "#ffffff",
        PanelAlt: "#eef3f8",
        Header: "#eef3f8",
        HeaderActive: "#e1e9f2",
        RowHover: "#e8f0f8",
        Border: "#d6dfe9",
        BorderStrong: "#b9c7d6",
        Text: "#18232f",
        Muted: "#4e5f70",
        Subtle: "#6f7d8c",
        Accent: "#2563eb",
        Gold: "#a86800",
        Up: "#d92d45",
        Down: "#0a9e63",
        Button: "#e8eef5",
        ButtonHover: "#dbe5f0",
        Input: "#ffffff",
        GridLine: "#e5ebf2",
        PanelSeparator: "#e2c7c9",
        ChartBackground: "#f6f8fb",
        ChartPanel: "#ffffff",
        ChartGrid: "#e1e7ee",
        ChartBorder: "#c9d3df",
        ChartText: "#1c2733",
        ChartMuted: "#697887",
        ChartUp: "#d92d45",
        ChartDown: "#009e9e",
        ChartCrosshair: "#4c5f72",
        ChartCrosshairLabel: "#dce5ef",
        ChartAccent: "#2563eb",
        ChartLastPrice: "#5f6f80");
}

/// <summary>深/浅主题调色板；UI 画刷与图表配色都从这里派生。</summary>
public sealed record UiPalette(
    string Background,
    string Surface,
    string Panel,
    string PanelAlt,
    string Header,
    string HeaderActive,
    string RowHover,
    string Border,
    string BorderStrong,
    string Text,
    string Muted,
    string Subtle,
    string Accent,
    string Gold,
    string Up,
    string Down,
    string Button,
    string ButtonHover,
    string Input,
    string GridLine,
    string PanelSeparator,
    string ChartBackground,
    string ChartPanel,
    string ChartGrid,
    string ChartBorder,
    string ChartText,
    string ChartMuted,
    string ChartUp,
    string ChartDown,
    string ChartCrosshair,
    string ChartCrosshairLabel,
    string ChartAccent,
    string ChartLastPrice);

/// <summary>调色板中的一个具名颜色。</summary>
public sealed record UiColorToken(string Name, string Hex);
