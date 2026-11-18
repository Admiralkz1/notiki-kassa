-- no-fk
-- Способы оплаты: наличные (cash), Kaspi перевод (kaspi), QR-код (qr).
-- Прежние значения card/transfer/other остаются допустимыми, чтобы исторические продажи и возвраты читались как раньше;
-- программа больше не позволяет выбирать их для новых продаж.
-- SQLite не умеет менять CHECK на месте, поэтому таблицы sales и refunds пересоздаются (порядок из документации SQLite, «12 шагов»):
-- раннер миграций отключает проверку внешних ключей на время этой миграции и проверяет их целостность перед COMMIT.

CREATE TABLE sales_new (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  sale_number TEXT NOT NULL UNIQUE,
  cashier_id INTEGER NOT NULL REFERENCES users(id),
  shift_id INTEGER NOT NULL REFERENCES kassa_shifts(id),
  subtotal_minor INTEGER NOT NULL CHECK (subtotal_minor >= 0),
  total_minor INTEGER NOT NULL CHECK (total_minor >= 0),
  payment_method TEXT NOT NULL CHECK (payment_method IN ('cash','kaspi','qr','card','transfer','other')),
  status TEXT NOT NULL CHECK (status IN ('completed')),
  created_at TEXT NOT NULL,
  completed_at TEXT NOT NULL,
  discount_percent_bp INTEGER NOT NULL DEFAULT 0 CHECK (discount_percent_bp BETWEEN 0 AND 9999),
  discount_minor INTEGER NOT NULL DEFAULT 0 CHECK (discount_minor >= 0),
  uid TEXT,
  terminal_code TEXT
);
INSERT INTO sales_new(id, sale_number, cashier_id, shift_id, subtotal_minor, total_minor, payment_method, status, created_at, completed_at, discount_percent_bp, discount_minor, uid, terminal_code)
  SELECT id, sale_number, cashier_id, shift_id, subtotal_minor, total_minor, payment_method, status, created_at, completed_at, discount_percent_bp, discount_minor, uid, terminal_code FROM sales;
DROP TABLE sales;
ALTER TABLE sales_new RENAME TO sales;
CREATE INDEX ix_sales_created ON sales(created_at);
CREATE INDEX ix_sales_cashier ON sales(cashier_id);
CREATE INDEX ix_sales_shift ON sales(shift_id);
CREATE UNIQUE INDEX ux_sales_uid ON sales(uid);
CREATE TRIGGER trg_sales_ids AFTER INSERT ON sales WHEN NEW.uid IS NULL OR NEW.terminal_code IS NULL BEGIN UPDATE sales SET uid = COALESCE(uid, lower(hex(randomblob(16)))), terminal_code = COALESCE(terminal_code, NULLIF((SELECT value FROM app_meta WHERE key = 'terminal_code'), '')) WHERE id = NEW.id; END;

CREATE TABLE refunds_new (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  original_sale_id INTEGER NOT NULL REFERENCES sales(id),
  user_id INTEGER NOT NULL REFERENCES users(id),
  shift_id INTEGER REFERENCES kassa_shifts(id),
  reason TEXT NOT NULL CHECK (length(trim(reason)) > 0),
  amount_minor INTEGER NOT NULL CHECK (amount_minor > 0),
  payment_method TEXT NOT NULL CHECK (payment_method IN ('cash','kaspi','qr','card','transfer','other')),
  created_at TEXT NOT NULL,
  uid TEXT,
  terminal_code TEXT
);
INSERT INTO refunds_new(id, original_sale_id, user_id, shift_id, reason, amount_minor, payment_method, created_at, uid, terminal_code)
  SELECT id, original_sale_id, user_id, shift_id, reason, amount_minor, payment_method, created_at, uid, terminal_code FROM refunds;
DROP TABLE refunds;
ALTER TABLE refunds_new RENAME TO refunds;
CREATE INDEX ix_refunds_sale ON refunds(original_sale_id);
CREATE INDEX ix_refunds_shift ON refunds(shift_id);
CREATE INDEX ix_refunds_created ON refunds(created_at);
CREATE UNIQUE INDEX ux_refunds_uid ON refunds(uid);
CREATE TRIGGER trg_refunds_ids AFTER INSERT ON refunds WHEN NEW.uid IS NULL OR NEW.terminal_code IS NULL BEGIN UPDATE refunds SET uid = COALESCE(uid, lower(hex(randomblob(16)))), terminal_code = COALESCE(terminal_code, NULLIF((SELECT value FROM app_meta WHERE key = 'terminal_code'), '')) WHERE id = NEW.id; END;
