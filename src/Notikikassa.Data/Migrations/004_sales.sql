CREATE TABLE sales (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  sale_number TEXT NOT NULL UNIQUE,
  cashier_id INTEGER NOT NULL REFERENCES users(id),
  shift_id INTEGER NOT NULL REFERENCES kassa_shifts(id),
  subtotal_minor INTEGER NOT NULL CHECK (subtotal_minor >= 0),
  total_minor INTEGER NOT NULL CHECK (total_minor >= 0),
  payment_method TEXT NOT NULL CHECK (payment_method IN ('cash','card','transfer','other')),
  status TEXT NOT NULL CHECK (status IN ('completed')),
  created_at TEXT NOT NULL,
  completed_at TEXT NOT NULL
);
CREATE INDEX ix_sales_created ON sales(created_at);
CREATE INDEX ix_sales_cashier ON sales(cashier_id);
CREATE INDEX ix_sales_shift ON sales(shift_id);
CREATE TABLE sale_items (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  sale_id INTEGER NOT NULL REFERENCES sales(id),
  catalog_item_id INTEGER NOT NULL REFERENCES catalog_items(id),
  item_name_snapshot TEXT NOT NULL,
  item_type_snapshot TEXT NOT NULL,
  sku_snapshot TEXT,
  quantity INTEGER NOT NULL CHECK (quantity > 0),
  unit_price_minor INTEGER NOT NULL CHECK (unit_price_minor >= 0),
  unit_cost_minor INTEGER,
  line_total_minor INTEGER NOT NULL
);
CREATE INDEX ix_sale_items_sale ON sale_items(sale_id);
CREATE INDEX ix_sale_items_item ON sale_items(catalog_item_id);
