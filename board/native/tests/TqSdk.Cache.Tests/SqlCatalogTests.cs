using Microsoft.Data.Sqlite;
using TqSdk.Sql;

namespace TqSdk.Cache.Tests;

public sealed class SqlCatalogTests
{
    [Fact]
    public void ClientStatementsPrepareAgainstSqlite()
    {
        Assert.Equal("x 'v'", Catalog.Render("x {{target}}", ("target", "'v'")));
        var root = Path.Combine(Path.GetTempPath(), $"tqsdk-sql-catalog-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "catalog.sqlite3");
            using var cache = new LocalMarketCache(path);
            using var connection = new SqliteConnection($"Data Source={path}");
            connection.Open();
            foreach (var entry in Catalog.All.Where(
                         entry => entry.Name.StartsWith("sqlite/client/", StringComparison.Ordinal)))
            {
                if (entry.Name.EndsWith("/schema", StringComparison.Ordinal)) continue;
                using var command = connection.CreateCommand();
                command.CommandText = entry.Sql;
                command.Prepare();
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
