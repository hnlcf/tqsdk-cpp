PRAGMA journal_mode=WAL;
PRAGMA synchronous=NORMAL;
PRAGMA busy_timeout=5000;
CREATE TABLE IF NOT EXISTS ticks (
    id          INTEGER PRIMARY KEY AUTOINCREMENT,
    symbol      TEXT    NOT NULL,
    datetime    TEXT    NOT NULL,
    last_price  REAL    NOT NULL,
    volume      INTEGER NOT NULL DEFAULT 0,
    bid1        REAL,
    ask1        REAL,
    payload     TEXT    NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_ticks_symbol_datetime
    ON ticks(symbol, datetime, id);
CREATE UNIQUE INDEX IF NOT EXISTS idx_ticks_unique
    ON ticks(symbol, datetime, last_price, volume, bid1, ask1);
CREATE TABLE IF NOT EXISTS tick_series (
    symbol        TEXT PRIMARY KEY,
    last_datetime TEXT    NOT NULL DEFAULT '',
    last_write_ns INTEGER NOT NULL DEFAULT 0,
    tick_count    INTEGER NOT NULL DEFAULT 0
) WITHOUT ROWID;
