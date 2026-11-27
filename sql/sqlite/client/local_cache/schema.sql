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
