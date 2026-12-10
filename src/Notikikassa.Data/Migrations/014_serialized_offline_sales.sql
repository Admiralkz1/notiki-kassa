-- Exclusive offline rights for serialized stock. Capability values are NEVER stored in SQLite.
ALTER TABLE catalog_items ADD COLUMN tracking_mode TEXT NOT NULL DEFAULT 'quantity'
  CHECK (tracking_mode IN ('quantity','serialized'));

-- Purchase cost is owned by CRM and must not be present in a local cashier database.
UPDATE catalog_items SET purchase_price_minor = NULL;

CREATE TABLE serialized_assignments (
  assignment_uid TEXT NOT NULL PRIMARY KEY,
  generation INTEGER NOT NULL CHECK (generation > 0),
  instance_uid TEXT NOT NULL,
  inventory_code TEXT NOT NULL,
  serial_number TEXT,
  catalog_item_uid TEXT NOT NULL,
  name TEXT NOT NULL,
  sku TEXT,
  sale_price_minor INTEGER NOT NULL CHECK (sale_price_minor > 0),
  status TEXT NOT NULL CHECK (status IN ('active','consumed','revoked')),
  consumed_sale_uid TEXT,
  received_at TEXT NOT NULL,
  updated_at TEXT NOT NULL,
  UNIQUE(instance_uid, generation)
);
CREATE INDEX serialized_assignments_active_idx ON serialized_assignments(status, catalog_item_uid);

ALTER TABLE sale_items ADD COLUMN instance_uid TEXT;
ALTER TABLE sale_items ADD COLUMN inventory_code TEXT;
ALTER TABLE sale_items ADD COLUMN serial_number TEXT;
ALTER TABLE sale_items ADD COLUMN assignment_uid TEXT;
ALTER TABLE sale_items ADD COLUMN assignment_generation INTEGER;
ALTER TABLE sale_items ADD COLUMN capability_proof TEXT;
