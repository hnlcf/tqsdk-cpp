SELECT payload FROM ticks WHERE symbol = ? ORDER BY datetime DESC, id DESC LIMIT ?
