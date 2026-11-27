SELECT count(*) FROM (SELECT DISTINCT symbol, duration_ns, datetime_ns
FROM kline_bars)
