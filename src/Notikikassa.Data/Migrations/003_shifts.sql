CREATE TABLE kassa_shifts (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  cashier_id INTEGER NOT NULL REFERENCES users(id),
  opening_amount_minor INTEGER NOT NULL CHECK (opening_amount_minor >= 0),
  expected_closing_amount_minor INTEGER,
  actual_closing_amount_minor INTEGER,
  difference_minor INTEGER,
  opened_at TEXT NOT NULL,
  closed_at TEXT,
  status TEXT NOT NULL CHECK (status IN ('open','closed'))
);
CREATE UNIQUE INDEX ux_shift_one_open_per_cashier ON kassa_shifts(cashier_id) WHERE status = 'open';
CREATE INDEX ix_shift_opened ON kassa_shifts(opened_at);
