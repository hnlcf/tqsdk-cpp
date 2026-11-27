SELECT payload FROM ticks WHERE symbol = ? AND datetime >= ? AND datetime <= ?
ORDER BY datetime ASC, id ASC LIMIT ?
