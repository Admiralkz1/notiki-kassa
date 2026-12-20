CREATE INDEX ix_catalog_visible_page ON catalog_items(is_active DESC, name, id);
CREATE INDEX ix_catalog_category_page ON catalog_items(category_id, is_active DESC, name, id);
CREATE INDEX ix_catalog_scan_sku ON catalog_items(sku COLLATE NOCASE) WHERE is_active=1;
CREATE INDEX ix_catalog_scan_barcode ON catalog_items(barcode COLLATE NOCASE) WHERE is_active=1;
CREATE INDEX ix_active_inventory_code ON serialized_assignments(inventory_code COLLATE NOCASE) WHERE status='active';
CREATE INDEX ix_active_serial_number ON serialized_assignments(serial_number COLLATE NOCASE) WHERE status='active';
