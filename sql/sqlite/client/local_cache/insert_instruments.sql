INSERT INTO instruments
    (instrument_id, exchange_id, class_name, product_id, name, expired, json, updated_at_ms)
VALUES
    ($id, $exchange, $class, $product, $name, $expired, $json, $updated);
