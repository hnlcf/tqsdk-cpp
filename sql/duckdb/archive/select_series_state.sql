SELECT symbol, duration_ns, earliest_ns, latest_ns, complete_before_ns,
history_complete, last_probe_ns, status, last_error, last_run_ns
FROM series_state WHERE symbol=? AND duration_ns=?
ORDER BY last_run_ns DESC, rowid DESC LIMIT 1
