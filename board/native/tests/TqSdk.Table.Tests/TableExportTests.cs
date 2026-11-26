using TqSdk.Table;
using Xunit;

namespace TqSdk.Table.Tests;

public sealed class TableExportTests
{
    [Fact]
    public void BuildCsv_WritesHeaderAndRowsInOrder()
    {
        var csv = TableExport.BuildCsv(
            ["合约", "方向", "手数"],
            [
                ["rb2701", "多", "1"],
                ["ag2612", "空", "2"],
            ]);

        Assert.Equal("合约,方向,手数\nrb2701,多,1\nag2612,空,2\n", csv);
    }

    [Fact]
    public void BuildCsv_QuotesDelimiterQuoteAndNewline()
    {
        var csv = TableExport.BuildCsv(
            ["a", "b"],
            [
                ["x,y", "say \"hi\""],
                ["line1\nline2", ""],
            ]);

        Assert.Equal("a,b\n\"x,y\",\"say \"\"hi\"\"\"\n\"line1\nline2\",\n", csv);
    }

    [Fact]
    public void BuildTsv_UsesTabAndQuotesEmbeddedTabs()
    {
        var tsv = TableExport.BuildTsv(
            ["合约", "备注"],
            [["rb2701", "a\tb"]]);

        Assert.Equal("合约\t备注\nrb2701\t\"a\tb\"\n", tsv);
    }

    [Fact]
    public void Build_WithoutRowsStillWritesHeader()
    {
        Assert.Equal("a,b\n", TableExport.BuildCsv(["a", "b"], []));
    }

    [Fact]
    public void Build_WithEmptyInputWritesNothing()
    {
        Assert.Equal("\n", TableExport.BuildCsv([], []));
    }
}
