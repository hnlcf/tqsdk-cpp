SELECT count(*) FROM (SELECT DISTINCT symbol, duration_ns FROM series_state)
