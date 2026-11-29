using TqSdk.Contracts;

namespace TqSdk.Desktop.Tests;

public sealed class SettlementArchiveTests
{
    [Fact]
    public void WritesIndexesReadsAndExportsPdf()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tq-settlement-{Guid.NewGuid():N}");
        var previous = Environment.GetEnvironmentVariable("TQSDK_SETTLEMENT_ARCHIVE_DIR");
        Environment.SetEnvironmentVariable("TQSDK_SETTLEMENT_ARCHIVE_DIR", root);
        try
        {
            var settlement = new SettlementDto
            {
                TradingDay = "20261128",
                BrokerId = "9999",
                SettlementId = 7,
                Content = "结算单正文\n第二行 中文",
            };
            var path = SettlementArchive.Write("ctp-a", settlement, "20261128");
            Assert.NotNull(path);
            Assert.True(File.Exists(path));
            Assert.Equal(["20261128"], SettlementArchive.ListDays("ctp-a"));
            Assert.Contains("结算单正文", SettlementArchive.Read("ctp-a", "20261128"));

            var pdf = Path.Combine(root, "settlement.pdf");
            SettlementArchive.ExportPdf(pdf, "CTP 结算单", settlement.Content);
            Assert.True(File.Exists(pdf));
            Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(pdf), 0, 4));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TQSDK_SETTLEMENT_ARCHIVE_DIR", previous);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void MissingArchiveReturnsNullAndEmptyIndex()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tq-settlement-{Guid.NewGuid():N}");
        var previous = Environment.GetEnvironmentVariable("TQSDK_SETTLEMENT_ARCHIVE_DIR");
        Environment.SetEnvironmentVariable("TQSDK_SETTLEMENT_ARCHIVE_DIR", root);
        try
        {
            Assert.Empty(SettlementArchive.ListDays("missing"));
            Assert.Null(SettlementArchive.Read("missing", "20261128"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TQSDK_SETTLEMENT_ARCHIVE_DIR", previous);
        }
    }
}
