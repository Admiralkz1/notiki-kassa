CREATE TABLE receipt_documents (
    receipt_uid TEXT NOT NULL PRIMARY KEY,
    number TEXT NOT NULL UNIQUE,
    sale_id INTEGER NOT NULL REFERENCES sales(id),
    refund_id INTEGER UNIQUE REFERENCES refunds(id),
    original_receipt_uid TEXT REFERENCES receipt_documents(receipt_uid),
    occurred_at TEXT NOT NULL,
    created_at TEXT NOT NULL,
    snapshot_json TEXT NOT NULL,
    CHECK ((refund_id IS NULL) = (original_receipt_uid IS NULL))
);
CREATE UNIQUE INDEX receipt_per_sale ON receipt_documents(sale_id) WHERE refund_id IS NULL;
CREATE INDEX receipt_history ON receipt_documents(occurred_at, sale_id);
CREATE TRIGGER immutable_receipt_update BEFORE UPDATE ON receipt_documents
BEGIN SELECT RAISE(ABORT,'immutable receipt'); END;
CREATE TRIGGER immutable_receipt_delete BEFORE DELETE ON receipt_documents
BEGIN SELECT RAISE(ABORT,'immutable receipt'); END;
CREATE TRIGGER immutable_receipt_replace BEFORE INSERT ON receipt_documents
WHEN EXISTS (SELECT 1 FROM receipt_documents WHERE receipt_uid=NEW.receipt_uid OR number=NEW.number
    OR refund_id=NEW.refund_id OR (refund_id IS NULL AND NEW.refund_id IS NULL AND sale_id=NEW.sale_id))
BEGIN SELECT RAISE(ABORT,'duplicate receipt'); END;
INSERT INTO app_meta(key,value) VALUES('receipt_originals_suspended','1');
