using System.Text.Json;
using Microsoft.Data.Sqlite;
using TqSdk.Contracts;

namespace TqSdk.Cache;

/// <summary>
/// Client-owned local market cache. The native client is the authority for its
/// own cache; the node cache remains an implementation detail for the archived
/// Web deployment.
/// </summary>
public sealed class LocalMarketCache : IDisposable
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private bool _disposed;

    public LocalMarketCache(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("database path is required", nameof(databasePath));
        }
        var directory = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        DatabasePath = Path.GetFullPath(databasePath);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
        }.ToString();
        Initialize();
    }

    public string DatabasePath { get; }

    public static string DefaultDatabasePath
    {
        get
        {
            var root = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (string.IsNullOrWhiteSpace(root))
            {
                root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            }
            if (string.IsNullOrWhiteSpace(root)) root = Path.GetTempPath();
            return Path.Combine(root, "tqsdk", "board", "market-cache.sqlite3");
        }
    }

    public async Task ReplaceInstrumentsAsync(
        IReadOnlyCollection<InstrumentDto> instruments,
        CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM instruments;";
                await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                """
                INSERT INTO instruments
                    (instrument_id, exchange_id, class_name, product_id, name, expired, json, updated_at_ms)
                VALUES
                    ($id, $exchange, $class, $product, $name, $expired, $json, $updated);
                """;
            AddInstrumentParameters(insert);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var instrument in instruments)
            {
                if (string.IsNullOrWhiteSpace(instrument.InstrumentId)) continue;
                insert.Parameters["$id"].Value = instrument.InstrumentId;
                insert.Parameters["$exchange"].Value = instrument.ExchangeId;
                insert.Parameters["$class"].Value = instrument.ClassName;
                insert.Parameters["$product"].Value = instrument.ProductId;
                insert.Parameters["$name"].Value = instrument.Name;
                insert.Parameters["$expired"].Value = instrument.Expired ? 1 : 0;
                insert.Parameters["$json"].Value = JsonSerializer.Serialize(
                    instrument,
                    ContractsJsonContext.Default.InstrumentDto);
                insert.Parameters["$updated"].Value = now;
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<IReadOnlyList<InstrumentDto>> LoadInstrumentsAsync(
        CancellationToken cancellationToken = default)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT json FROM instruments ORDER BY instrument_id;";
        var result = new List<InstrumentDto>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var json = reader.GetString(0);
            var instrument = JsonSerializer.Deserialize(
                json,
                ContractsJsonContext.Default.InstrumentDto);
            if (instrument is not null) result.Add(instrument);
        }
        return result;
    }

    public async Task UpsertKlinesAsync(
        string symbol,
        long durationNs,
        IReadOnlyCollection<KlineBarDto> bars,
        CancellationToken cancellationToken = default)
    {
        if (bars.Count == 0) return;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                INSERT INTO klines
                    (symbol, duration_ns, time_ms, open, high, low, close, volume, open_oi, close_oi)
                VALUES
                    ($symbol, $duration, $time, $open, $high, $low, $close, $volume, $open_oi, $close_oi)
                ON CONFLICT(symbol, duration_ns, time_ms) DO UPDATE SET
                    open = excluded.open,
                    high = excluded.high,
                    low = excluded.low,
                    close = excluded.close,
                    volume = excluded.volume,
                    open_oi = excluded.open_oi,
                    close_oi = excluded.close_oi;
                """;
            AddKlineParameters(command);
            foreach (var bar in bars)
            {
                command.Parameters["$symbol"].Value = symbol;
                command.Parameters["$duration"].Value = durationNs;
                command.Parameters["$time"].Value = TqTime.ToMilliseconds(bar.DateTime);
                command.Parameters["$open"].Value = bar.Open;
                command.Parameters["$high"].Value = bar.High;
                command.Parameters["$low"].Value = bar.Low;
                command.Parameters["$close"].Value = bar.Close;
                command.Parameters["$volume"].Value = bar.Volume;
                command.Parameters["$open_oi"].Value = (object?)bar.OpenOi ?? DBNull.Value;
                command.Parameters["$close_oi"].Value = (object?)bar.CloseOi ?? DBNull.Value;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<IReadOnlyList<KlineBarDto>> LoadKlinesAsync(
        string symbol,
        long durationNs,
        int limit = 500,
        long? before = null,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0) return [];
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT time_ms, open, high, low, close, volume, open_oi, close_oi
            FROM klines
            WHERE symbol = $symbol AND duration_ns = $duration
              AND ($before IS NULL OR time_ms < $before)
            ORDER BY time_ms DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$symbol", symbol);
        command.Parameters.AddWithValue("$duration", durationNs);
        command.Parameters.AddWithValue(
            "$before",
            before is null ? (object)DBNull.Value : TqTime.ToMilliseconds(before.Value));
        command.Parameters.AddWithValue("$limit", limit);

        var descending = new List<KlineBarDto>(Math.Min(limit, 4096));
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            descending.Add(new KlineBarDto
            {
                DateTime = TqTime.ToNanoseconds(reader.GetInt64(0)),
                Open = reader.GetDouble(1),
                High = reader.GetDouble(2),
                Low = reader.GetDouble(3),
                Close = reader.GetDouble(4),
                Volume = reader.GetDouble(5),
                OpenOi = reader.IsDBNull(6) ? null : reader.GetInt64(6),
                CloseOi = reader.IsDBNull(7) ? null : reader.GetInt64(7),
            });
        }
        descending.Reverse();
        return descending;
    }

    public async Task<CacheStats> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
              (SELECT COUNT(*) FROM instruments),
              (SELECT COUNT(*) FROM klines),
              (SELECT COUNT(DISTINCT symbol || '|' || duration_ns) FROM klines);
            """;
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return default;
        var fileBytes = File.Exists(DatabasePath) ? new FileInfo(DatabasePath).Length : 0;
        return new CacheStats(reader.GetInt32(0), reader.GetInt64(1), reader.GetInt32(2), fileBytes);
    }

    public async Task PruneKlinesAsync(int maxBarsPerSeries, CancellationToken cancellationToken = default)
    {
        if (maxBarsPerSeries <= 0) return;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                DELETE FROM klines
                WHERE rowid IN (
                    SELECT rowid FROM (
                        SELECT rowid,
                               ROW_NUMBER() OVER (
                                   PARTITION BY symbol, duration_ns
                                   ORDER BY time_ms DESC
                               ) AS row_number
                        FROM klines
                    )
                    WHERE row_number > $max_bars
                );
                """;
            command.Parameters.AddWithValue("$max_bars", maxBarsPerSeries);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task SetMetaAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                INSERT INTO meta (key, value) VALUES ($key, $value)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """;
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$value", value);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<string?> GetMetaAsync(string key, CancellationToken cancellationToken = default)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM meta WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value as string;
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            foreach (var table in new[] { "instruments", "klines", "meta" })
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = $"DELETE FROM {table};";
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _writeGate.Dispose();
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout = 5000;";
        command.ExecuteNonQuery();
        return connection;
    }

    private void Initialize()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;

            CREATE TABLE IF NOT EXISTS instruments (
                instrument_id TEXT PRIMARY KEY,
                exchange_id TEXT NOT NULL,
                class_name TEXT NOT NULL,
                product_id TEXT NOT NULL,
                name TEXT NOT NULL,
                expired INTEGER NOT NULL,
                json TEXT NOT NULL,
                updated_at_ms INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_instruments_exchange ON instruments(exchange_id);

            CREATE TABLE IF NOT EXISTS klines (
                symbol TEXT NOT NULL,
                duration_ns INTEGER NOT NULL,
                time_ms INTEGER NOT NULL,
                open REAL NOT NULL,
                high REAL NOT NULL,
                low REAL NOT NULL,
                close REAL NOT NULL,
                volume REAL NOT NULL,
                open_oi INTEGER NULL,
                close_oi INTEGER NULL,
                PRIMARY KEY (symbol, duration_ns, time_ms)
            );
            CREATE INDEX IF NOT EXISTS idx_klines_lookup
                ON klines(symbol, duration_ns, time_ms DESC);

            CREATE TABLE IF NOT EXISTS meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();
    }

    private static void AddInstrumentParameters(SqliteCommand command)
    {
        command.Parameters.Add("$id", SqliteType.Text);
        command.Parameters.Add("$exchange", SqliteType.Text);
        command.Parameters.Add("$class", SqliteType.Text);
        command.Parameters.Add("$product", SqliteType.Text);
        command.Parameters.Add("$name", SqliteType.Text);
        command.Parameters.Add("$expired", SqliteType.Integer);
        command.Parameters.Add("$json", SqliteType.Text);
        command.Parameters.Add("$updated", SqliteType.Integer);
    }

    private static void AddKlineParameters(SqliteCommand command)
    {
        command.Parameters.Add("$symbol", SqliteType.Text);
        command.Parameters.Add("$duration", SqliteType.Integer);
        command.Parameters.Add("$time", SqliteType.Integer);
        command.Parameters.Add("$open", SqliteType.Real);
        command.Parameters.Add("$high", SqliteType.Real);
        command.Parameters.Add("$low", SqliteType.Real);
        command.Parameters.Add("$close", SqliteType.Real);
        command.Parameters.Add("$volume", SqliteType.Real);
        command.Parameters.Add("$open_oi", SqliteType.Integer);
        command.Parameters.Add("$close_oi", SqliteType.Integer);
    }
}

public readonly record struct CacheStats(int Instruments, long Klines, int KlineSeries, long FileBytes);
