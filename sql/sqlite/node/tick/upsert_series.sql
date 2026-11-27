INSERT INTO tick_series(symbol, last_datetime, last_write_ns, tick_count)
VALUES(?, ?, ?, ?) ON CONFLICT(symbol) DO UPDATE SET
last_datetime=excluded.last_datetime, last_write_ns=excluded.last_write_ns,
tick_count=excluded.tick_count
