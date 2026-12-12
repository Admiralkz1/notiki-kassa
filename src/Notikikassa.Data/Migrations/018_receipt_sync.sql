CREATE TABLE receipt_sync (
 receipt_uid TEXT PRIMARY KEY NOT NULL REFERENCES receipt_documents(receipt_uid),
 event_uid TEXT UNIQUE NOT NULL, entity_uid TEXT NOT NULL, payload_sha256 TEXT NOT NULL,
 extended INTEGER NOT NULL, state TEXT NOT NULL, checked_at TEXT, assemblies TEXT
);
CREATE INDEX receipt_sync_due ON receipt_sync(state,checked_at);
INSERT INTO receipt_sync(receipt_uid,event_uid,entity_uid,payload_sha256,extended,state)
 SELECT d.receipt_uid,o.event_uid,o.entity_uid,o.payload_sha256,0,o.status FROM sync_outbox o
 JOIN receipt_documents d ON d.receipt_uid=(CASE o.event_type WHEN 'sale.completed' THEN 'ks-' WHEN 'refund.created' THEN 'kr-' END)||o.entity_uid;
CREATE TRIGGER receipt_sync_ack AFTER UPDATE OF status ON sync_outbox
WHEN NEW.status IN ('acked','rejected')
BEGIN
 UPDATE receipt_sync SET state=NEW.status WHERE event_uid=NEW.event_uid AND state='pending';
END;
