SELECT datetime_ns, open, high, low, close, volume, open_oi, close_oi
FROM (SELECT datetime_ns, open, high, low, close, volume, open_oi,
close_oi, row_number() OVER (PARTITION BY symbol, duration_ns, datetime_ns
ORDER BY updated_ns DESC, rowid DESC) AS rn FROM kline_bars
WHERE symbol=? AND duration_ns=? AND datetime_ns>=? AND datetime_ns<?)
WHERE rn=1 ORDER BY datetime_ns ASC LIMIT ?
