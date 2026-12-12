ALTER TABLE receipt_print_outbox ADD COLUMN attempts INTEGER NOT NULL DEFAULT 0;
ALTER TABLE receipt_print_outbox ADD COLUMN retry_at TEXT;
ALTER TABLE receipt_print_outbox ADD COLUMN last_status TEXT;
CREATE INDEX receipt_print_delivery ON receipt_print_outbox(retry_at);
