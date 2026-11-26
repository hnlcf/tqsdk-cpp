using TqSdk.Table;
using Xunit;

namespace TqSdk.Table.Tests;

public sealed class TableSortStateTests
{
    private sealed record Row(string Symbol, double Pnl, int Index);

    private static List<Row> Rows() =>
    [
        new("rb2701", 12.5, 0),
        new("ag2612", -8, 1),
        new("rb2701", 0, 2),
        new("au2612", 12.5, 3),
    ];

    private static object? Key(Row row, string key) => key switch
    {
        "symbol" => row.Symbol,
        "pnl" => row.Pnl,
        "index" => row.Index,
        _ => null,
    };

    [Fact]
    public void Toggle_CyclesAscendingDescendingAndNone()
    {
        var state = new TableSortState();

        var first = state.Toggle("pnl");
        Assert.Equal(TableSortDirection.Ascending, first?.Direction);
        Assert.Equal("pnl", first?.Key);

        var second = state.Toggle("pnl");
        Assert.Equal(TableSortDirection.Descending, second?.Direction);

        var third = state.Toggle("pnl");
        Assert.Null(third);
        Assert.Null(state.Current);
    }

    [Fact]
    public void Toggle_NewColumn_RestartsAscending()
    {
        var state = new TableSortState();
        state.Toggle("pnl");
        var next = state.Toggle("symbol");

        Assert.Equal("symbol", next?.Key);
        Assert.Equal(TableSortDirection.Ascending, next?.Direction);
    }

    [Fact]
    public void Apply_SortsNumericallyAndKeepsStableOrder()
    {
        var state = new TableSortState();
        state.Toggle("pnl");

        var sorted = state.Apply(Rows(), Key);

        Assert.Equal([-8d, 0d, 12.5d, 12.5d], sorted.Select(row => row.Pnl));
        Assert.Equal([1, 2, 0, 3], sorted.Select(row => row.Index));
    }

    [Fact]
    public void Apply_Descending_ReversesValuesButKeepsStableTies()
    {
        var state = new TableSortState();
        state.Toggle("pnl");
        state.Toggle("pnl");

        var sorted = state.Apply(Rows(), Key);

        Assert.Equal([12.5d, 12.5d, 0d, -8d], sorted.Select(row => row.Pnl));
        Assert.Equal([0, 3, 2, 1], sorted.Select(row => row.Index));
    }

    [Fact]
    public void Apply_WithoutSort_PreservesInputOrder()
    {
        var rows = Rows();
        var result = new TableSortState().Apply(rows, Key);

        Assert.Equal(rows.Select(row => row.Index), result.Select(row => row.Index));
    }

    [Fact]
    public void Apply_MixedNumericTypes_CompareNumerically()
    {
        var rows = new (string Key, object? Value)[]
        {
            ("a", 10L),
            ("b", 2.5),
            ("c", (short)7),
        };
        var state = new TableSortState();
        state.Toggle("value");

        var sorted = state.Apply(rows, (row, _) => row.Value).ToList();

        Assert.Equal(["b", "c", "a"], sorted.Select(row => row.Key));
    }
}

public sealed class TableLayoutStoreTests
{
    [Fact]
    public void SaveAndReload_PreservesWidthVisibilityAndSort()
    {
        var path = TempPath();
        try
        {
            var store = new TableLayoutStore(path);
            Assert.True(store.SetWidth("positions", "symbol", 142.25));
            Assert.True(store.SetVisible("positions", "margin", false));
            Assert.True(store.SetSort("positions", "pnl", TableSortDirection.Descending));
            store.Save();

            var reloaded = new TableLayoutStore(path);
            Assert.Equal(142.5, reloaded.GetWidth("positions", "symbol"));
            Assert.False(reloaded.GetVisible("positions", "margin"));
            Assert.True(reloaded.GetVisible("positions", "symbol"));
            Assert.Equal(("pnl", TableSortDirection.Descending), reloaded.GetSort("positions"));
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void SetWidth_IgnoresInvalidValues()
    {
        var path = TempPath();
        try
        {
            var store = new TableLayoutStore(path);
            Assert.False(store.SetWidth("orders", "price", double.NaN));
            Assert.False(store.SetWidth("orders", "price", double.PositiveInfinity));
            Assert.False(store.SetWidth("orders", "price", 0));
            Assert.Null(store.GetWidth("orders", "price"));
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void CorruptFile_FallsBackToDefaults()
    {
        var path = TempPath();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{not-json");
            var store = new TableLayoutStore(path);

            Assert.Null(store.GetWidth("trades", "price"));
            Assert.True(store.GetVisible("trades", "price"));
            Assert.Equal((null, TableSortDirection.None), store.GetSort("trades"));
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void SetSort_None_ClearsPersistedSort()
    {
        var path = TempPath();
        try
        {
            var store = new TableLayoutStore(path);
            store.SetSort("orders", "time", TableSortDirection.Ascending);
            store.SetSort("orders", "time", TableSortDirection.None);

            Assert.Equal((null, TableSortDirection.None), store.GetSort("orders"));
        }
        finally
        {
            Cleanup(path);
        }
    }

    private static string TempPath() =>
        Path.Combine(Path.GetTempPath(), "tqsdk-table-tests", Guid.NewGuid().ToString("N"), "tables.json");

    private static void Cleanup(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (directory is not null && Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    [Fact]
    public void TableLayoutStorePersistsColumnOrder()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tq-table-order-{Guid.NewGuid():N}.json");
        try
        {
            var store = new TableLayoutStore(path);
            Assert.True(store.SetOrder("watchlist-a", ["name", "symbol", "last"]));
            Assert.False(store.SetOrder("watchlist-a", ["name", "symbol", "last"]));
            store.Save();

            var reloaded = new TableLayoutStore(path);
            Assert.Equal(["name", "symbol", "last"], reloaded.GetOrder("watchlist-a"));
            Assert.Null(reloaded.GetOrder("watchlist-b"));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
