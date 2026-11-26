using Avalonia.Controls;
using TqSdk.Layout;
using TqSdk.MarketData.Client;

namespace TqSdk.Desktop;

/// <summary>
/// 默认交易页右栏的组件工厂。PanelLayoutView 只负责布局，
/// 每个 panel 的内容由这里创建；四个组件共享主窗口的 WorkspaceContext。
/// 同一类组件允许被切分/复制多次，因此按类型保存列表并统一刷新。
/// </summary>
internal sealed class MainTradePanelFactory(WorkspaceContext context) : IPanelComponentFactory
{
    private readonly List<WorkspaceQuoteWidget> _quotes = [];
    private readonly List<WorkspaceTapeWidget> _tapes = [];
    private readonly List<WorkspaceOrderBookWidget> _books = [];
    private readonly List<WorkspaceOrderTicketWidget> _tickets = [];

    public Control Create(PanelLayoutNode panel)
    {
        switch (panel.Component)
        {
            case "quote":
                {
                    var quote = new WorkspaceQuoteWidget();
                    _quotes.Add(quote);
                    return quote;
                }
            case "tape":
                {
                    var tape = new WorkspaceTapeWidget();
                    _tapes.Add(tape);
                    return tape;
                }
            case "order-book":
                {
                    var book = new WorkspaceOrderBookWidget((price, side) =>
                    {
                        foreach (var ticket in _tickets) ticket.SetPrice(price, side);
                    });
                    _books.Add(book);
                    return book;
                }
            case "order-ticket":
                {
                    var ticket = new WorkspaceOrderTicketWidget(context);
                    _tickets.Add(ticket);
                    return ticket;
                }
            default:
                {
                    var quote = new WorkspaceQuoteWidget();
                    _quotes.Add(quote);
                    return quote;
                }
        }
    }

    public void Dispose(PanelLayoutNode panel, Control control)
    {
        _ = panel;
        switch (control)
        {
            case WorkspaceQuoteWidget quote: _quotes.Remove(quote); break;
            case WorkspaceTapeWidget tape: _tapes.Remove(tape); break;
            case WorkspaceOrderBookWidget book: _books.Remove(book); break;
            case WorkspaceOrderTicketWidget ticket: _tickets.Remove(ticket); break;
        }
    }

    public void Update(QuoteSnapshot? quote)
    {
        foreach (var widget in _quotes) widget.Update(quote);
        foreach (var widget in _tapes) widget.Update(quote);
        foreach (var widget in _books) widget.Update(quote);
        foreach (var widget in _tickets) widget.Update();
    }
}
