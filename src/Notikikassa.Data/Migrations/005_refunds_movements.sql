CREATE TABLE refunds (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  original_sale_id INTEGER NOT NULL REFERENCES sales(id),
  user_id INTEGER NOT NULL REFERENCES users(id),
  shift_id INTEGER REFERENCES kassa_shifts(id),
  reason TEXT NOT NULL CHECK (length(trim(reason)) > 0),
  amount_minor INTEGER NOT NULL CHECK (amount_minor > 0),
  payment_method TEXT NOT NULL CHECK (payment_method IN ('cash','card','transfer','other')),
  created_at TEXT NOT NULL
);
CREATE INDEX ix_refunds_sale ON refunds(original_sale_id);
CREATE INDEX ix_refunds_shift ON refunds(shift_id);
CREATE INDEX ix_refunds_created ON refunds(created_at);
CREATE TABLE refund_items (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  refund_id INTEGER NOT NULL REFERENCES refunds(id),
  sale_item_id INTEGER NOT NULL REFERENCES sale_items(id),
  quantity INTEGER NOT NULL CHECK (quantity > 0),
  amount_minor INTEGER NOT NULL CHECK (amount_minor > 0)
);
CREATE INDEX ix_refund_items_refund ON refund_items(refund_id);
CREATE INDEX ix_refund_items_sale_item ON refund_items(sale_item_id);
CREATE TABLE kassa_movements (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  shift_id INTEGER NOT NULL REFERENCES kassa_shifts(id),
  user_id INTEGER NOT NULL REFERENCES users(id),
  type TEXT NOT NULL CHECK (type IN ('kassa_in','kassa_out')),
  amount_minor INTEGER NOT NULL CHECK (amount_minor > 0),
  reason TEXT NOT NULL CHECK (length(trim(reason)) > 0),
  created_at TEXT NOT NULL
);
CREATE INDEX ix_movements_shift ON kassa_movements(shift_id);
