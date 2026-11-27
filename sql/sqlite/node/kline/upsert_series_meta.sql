INSERT INTO kline_series(symbol, duration_ns, last_bar_ns, last_write_ns, bar_count)
VALUES(?,?,
  COALESCE((SELECT MAX(datetime_ns) FROM kline_bars WHERE symbol=? AND duration_ns=?),0),
  ?,
  (SELECT COUNT(*) FROM kline_bars WHERE symbol=? AND duration_ns=?))
ON CONFLICT(symbol, duration_ns) DO UPDATE SET
last_bar_ns=excluded.last_bar_ns, last_write_ns=excluded.last_write_ns,
bar_count=excluded.bar_count
