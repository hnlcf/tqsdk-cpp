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
