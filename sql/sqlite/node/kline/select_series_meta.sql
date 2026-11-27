SELECT last_bar_ns, last_write_ns, bar_count FROM kline_series
WHERE symbol = ? AND duration_ns = ?
