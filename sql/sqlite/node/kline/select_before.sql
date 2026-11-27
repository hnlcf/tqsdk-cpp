SELECT datetime_ns, open, high, low, close, volume, open_oi, close_oi
FROM kline_bars WHERE symbol = ? AND duration_ns = ? AND datetime_ns < ?
ORDER BY datetime_ns DESC LIMIT ?
