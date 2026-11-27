CREATE OR REPLACE TEMP TABLE _tick_import (
datetime VARCHAR, symbol VARCHAR,
last_price DOUBLE, highest DOUBLE, lowest DOUBLE, open DOUBLE,
close DOUBLE, pre_close DOUBLE, pre_settlement DOUBLE,
average DOUBLE, turnover DOUBLE, open_interest DOUBLE,
volume UBIGINT,
bid_price1 DOUBLE, bid_price2 DOUBLE, bid_price3 DOUBLE, bid_price4 DOUBLE,
bid_price5 DOUBLE,
ask_price1 DOUBLE, ask_price2 DOUBLE, ask_price3 DOUBLE, ask_price4 DOUBLE,
ask_price5 DOUBLE,
bid_volume1 UBIGINT, bid_volume2 UBIGINT, bid_volume3 UBIGINT, bid_volume4
UBIGINT, bid_volume5 UBIGINT,
ask_volume1 UBIGINT, ask_volume2 UBIGINT, ask_volume3 UBIGINT, ask_volume4
UBIGINT, ask_volume5 UBIGINT)
