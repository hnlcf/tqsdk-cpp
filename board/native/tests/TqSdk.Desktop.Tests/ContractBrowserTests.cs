using TqSdk.Contracts;
using TqSdk.Desktop;

namespace TqSdk.Desktop.Tests;

public sealed class ContractBrowserTests
{
    private static InstrumentDto Instrument(string id, string exchange, string product, string productName) => new()
    {
        InstrumentId = id,
        ExchangeId = exchange,
        Product = product,
        ProductName = productName,
        Name = id,
    };

    private static readonly InstrumentDto[] Catalog =
    [
        Instrument("CFFEX.IF2612", "CFFEX", "CFFEX.IF", "沪深300"),
        Instrument("CFFEX.IF2701", "CFFEX", "CFFEX.IF", "沪深300"),
        Instrument("CFFEX.IO2612-C-3900", "CFFEX", "CSI.000300", "沪深300指数期权") with
        {
            ClassName = "OPTION",
        },
        Instrument("SHFE.rb2701", "SHFE", "SHFE.rb", "螺纹钢"),
        Instrument("SHFE.rb2701C3800", "SHFE", "SHFE.rb", "螺纹钢期权") with
        {
            ClassName = "FUTURE_OPTION",
        },
        Instrument("SHFE.rb2612-rb2701", "SHFE", "SHFE.rb2612-rb", "螺纹跨期") with
        {
            ClassName = "FUTURE_COMBINE",
        },
        Instrument("SSWE.ALH", "SSWE", "SSWE.AL", "铝现货") with
        {
            ClassName = "SPOT",
        },
        Instrument("CSI.000300", "CSI", "CSI.000300", "沪深300指数") with
        {
            ClassName = "INDEX",
        },
        Instrument("DCE.m2701", "DCE", "DCE.m", "豆粕"),
        Instrument("DCE.l2701F", "DCE", "DCE.l2701F", "月均聚乙烯") with
        {
            Name = "月均聚乙烯2701",
            ProductId = "l",
        },
        Instrument("KQ.m@DCE.m", "KQ", "", ""),
        Instrument("KQ.i@DCE.m", "KQ", "", ""),
    ];

    [Fact]
    public void ExchangesExcludeSyntheticKq()
    {
        Assert.Equal(["CFFEX", "DCE", "SHFE"], ContractBrowser.Exchanges(Catalog));
    }

    [Fact]
    public void MainAndIndexScopesFilterContinuousSymbols()
    {
        Assert.Equal(["KQ.m@DCE.m"],
            ContractBrowser.Apply(Catalog, ContractScope.Main).Select(item => item.InstrumentId));
        Assert.Equal(["KQ.i@DCE.m"],
            ContractBrowser.Apply(Catalog, ContractScope.Index).Select(item => item.InstrumentId));
    }

    [Fact]
    public void ExchangeScopeCanFilterProduct()
    {
        var all = ContractBrowser.Apply(Catalog, ContractScope.Exchange, "CFFEX");
        Assert.Equal(2, all.Count);
        Assert.DoesNotContain(all, item => item.ClassName == "OPTION");
        var indexOptions = ContractBrowser.Apply(Catalog, ContractScope.Exchange, "CFFEX", "CSI.000300");
        Assert.Empty(indexOptions);
    }

    [Fact]
    public void ProductsAreDeduplicatedAndSortedByLabel()
    {
        var products = ContractBrowser.Products(Catalog, "CFFEX");
        Assert.Single(products);
        Assert.Contains(products, item => item.Product == "CFFEX.IF" && item.Label == "沪深300");
    }

    [Fact]
    public void FuturesOnlyFilterHidesOptionsCombosSpotsAndIndexes()
    {
        var all = ContractBrowser.Apply(Catalog, ContractScope.All);
        Assert.DoesNotContain(all, item => item.ClassName is "OPTION" or "FUTURE_OPTION" or "FUTURE_COMBINE" or "SPOT" or "INDEX");
        Assert.DoesNotContain(all, item => item.ExchangeId is "SSWE" or "CSI");
        Assert.Equal(6, all.Count);
    }

    [Fact]
    public void DceMonthlyAverageContractsAreHidden()
    {
        var all = ContractBrowser.Apply(Catalog, ContractScope.All);
        Assert.DoesNotContain(all, item => item.InstrumentId == "DCE.l2701F");

        var dceProducts = ContractBrowser.Products(Catalog, "DCE");
        Assert.Single(dceProducts);
        Assert.Equal("DCE.m", dceProducts[0].Product);
        Assert.Equal("豆粕", dceProducts[0].Label);
    }

    [Fact]
    public void ExchangeLabelsUseChineseNames()
    {
        Assert.Equal("中金所", ContractBrowser.ExchangeLabel("CFFEX"));
        Assert.Equal("能源中心", ContractBrowser.ExchangeLabel("INE"));
        Assert.Equal("XYZ", ContractBrowser.ExchangeLabel("XYZ"));
    }
}
