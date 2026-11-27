CREATE TABLE IF NOT EXISTS kline_bars (
    symbol VARCHAR NOT NULL,
    duration_ns BIGINT NOT NULL,
    datetime_ns BIGINT NOT NULL,
    open DOUBLE NOT NULL,
    high DOUBLE NOT NULL,
    low DOUBLE NOT NULL,
    close DOUBLE NOT NULL,
    volume UBIGINT NOT NULL,
    open_oi UBIGINT NOT NULL,
    close_oi UBIGINT NOT NULL,
    source VARCHAR NOT NULL,
    updated_ns BIGINT NOT NULL
);
DROP INDEX IF EXISTS kline_bars_unique;
CREATE INDEX IF NOT EXISTS kline_bars_lookup
    ON kline_bars(symbol, duration_ns, datetime_ns);
CREATE TABLE IF NOT EXISTS series_state (
    symbol VARCHAR NOT NULL,
    duration_ns BIGINT NOT NULL,
    earliest_ns BIGINT NOT NULL,
    latest_ns BIGINT NOT NULL,
    complete_before_ns BIGINT NOT NULL,
    history_complete BOOLEAN NOT NULL DEFAULT FALSE,
    last_probe_ns BIGINT NOT NULL DEFAULT 0,
    status VARCHAR NOT NULL,
    last_error VARCHAR NOT NULL,
    last_run_ns BIGINT NOT NULL
);
DROP INDEX IF EXISTS series_state_unique;
CREATE INDEX IF NOT EXISTS series_state_lookup
    ON series_state(symbol, duration_ns, last_run_ns);
ALTER TABLE series_state ADD COLUMN IF NOT EXISTS history_complete BOOLEAN DEFAULT FALSE;
ALTER TABLE series_state ADD COLUMN IF NOT EXISTS last_probe_ns BIGINT DEFAULT 0;
CREATE TABLE IF NOT EXISTS sync_runs (
    run_id VARCHAR NOT NULL,
    started_ns BIGINT NOT NULL,
    finished_ns BIGINT NOT NULL,
    kind VARCHAR NOT NULL,
    status VARCHAR NOT NULL,
    message VARCHAR NOT NULL
);
CREATE TABLE IF NOT EXISTS schema_meta (
    key VARCHAR NOT NULL PRIMARY KEY,
    value VARCHAR NOT NULL
);
INSERT OR REPLACE INTO schema_meta(key, value) VALUES ('schema_version', '2');
