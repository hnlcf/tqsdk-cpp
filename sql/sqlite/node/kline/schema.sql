PRAGMA journal_mode=WAL;
PRAGMA synchronous=NORMAL;
PRAGMA busy_timeout=5000;
CREATE TABLE IF NOT EXISTS kline_bars (
    symbol       TEXT    NOT NULL,
    duration_ns  INTEGER NOT NULL,
    datetime_ns  INTEGER NOT NULL,
    open         REAL    NOT NULL,
    high         REAL    NOT NULL,
    low          REAL    NOT NULL,
    close        REAL    NOT NULL,
    volume       INTEGER NOT NULL DEFAULT 0,
    open_oi      INTEGER NOT NULL DEFAULT 0,
    close_oi     INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (symbol, duration_ns, datetime_ns)
) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS kline_series (
    symbol        TEXT    NOT NULL,
    duration_ns   INTEGER NOT NULL,
    last_bar_ns   INTEGER NOT NULL DEFAULT 0,
    last_write_ns INTEGER NOT NULL DEFAULT 0,
    bar_count     INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (symbol, duration_ns)
) WITHOUT ROWID;
