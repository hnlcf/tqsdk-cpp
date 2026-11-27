DELETE FROM kline_bars WHERE symbol=? AND duration_ns=? AND datetime_ns NOT IN (
  SELECT datetime_ns FROM kline_bars WHERE symbol=? AND duration_ns=?
  ORDER BY datetime_ns DESC LIMIT ?)
