SELECT
  (SELECT COUNT(*) FROM instruments),
  (SELECT COUNT(*) FROM klines),
  (SELECT COUNT(DISTINCT symbol || '|' || duration_ns) FROM klines);
