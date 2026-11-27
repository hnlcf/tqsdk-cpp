INSERT INTO kline_bars(symbol, duration_ns, datetime_ns, open, high, low, close,
volume, open_oi, close_oi) VALUES(?,?,?,?,?,?,?,?,?,?)
ON CONFLICT(symbol, duration_ns, datetime_ns) DO UPDATE SET
open=excluded.open, high=excluded.high, low=excluded.low, close=excluded.close,
volume=excluded.volume, open_oi=excluded.open_oi, close_oi=excluded.close_oi
