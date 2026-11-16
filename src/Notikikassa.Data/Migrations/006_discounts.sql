-- Скидка на всю продажу в процентах. В sales.subtotal_minor — сумма до скидки, total_minor — к оплате.
-- В sale_items.line_total_minor уже хранится сумма строки к оплате (после распределения скидки).
-- Старые продажи получают скидку 0: subtotal = total, поэтому ничего не меняется.
ALTER TABLE sales ADD COLUMN discount_percent_bp INTEGER NOT NULL DEFAULT 0 CHECK (discount_percent_bp BETWEEN 0 AND 9999);
ALTER TABLE sales ADD COLUMN discount_minor INTEGER NOT NULL DEFAULT 0 CHECK (discount_minor >= 0);
