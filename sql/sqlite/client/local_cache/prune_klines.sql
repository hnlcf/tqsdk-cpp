DELETE FROM klines
WHERE rowid IN (
    SELECT rowid FROM (
        SELECT rowid,
               ROW_NUMBER() OVER (
                   PARTITION BY symbol, duration_ns
                   ORDER BY time_ms DESC
               ) AS row_number
        FROM klines
    )
    WHERE row_number > $max_bars
);
