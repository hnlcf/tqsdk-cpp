COPY (SELECT DISTINCT * FROM read_parquet({{sources}}) ORDER BY datetime, symbol)
TO {{target}} (FORMAT PARQUET, COMPRESSION ZSTD)
