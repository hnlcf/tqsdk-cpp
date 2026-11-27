DELETE FROM ticks WHERE symbol = ? AND id NOT IN
(SELECT id FROM ticks WHERE symbol = ? ORDER BY datetime DESC, id DESC LIMIT ?)
