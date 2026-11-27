SELECT time_ms, open, high, low, close, volume, open_oi, close_oi
FROM klines
WHERE symbol = $symbol AND duration_ns = $duration
  AND ($before IS NULL OR time_ms < $before)
ORDER BY time_ms DESC
LIMIT $limit;
