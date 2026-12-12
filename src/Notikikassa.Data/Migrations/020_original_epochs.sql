CREATE TABLE receipt_epochs (
 receipt_uid TEXT PRIMARY KEY NOT NULL REFERENCES receipt_documents(receipt_uid),
 epoch TEXT NOT NULL
);
CREATE TRIGGER receipt_epoch AFTER INSERT ON receipt_documents
WHEN (SELECT value FROM app_meta WHERE key='receipt_originals_suspended')='0'
 AND (SELECT value FROM app_meta WHERE key='receipt_epoch') IS NOT NULL
BEGIN
 INSERT INTO receipt_epochs VALUES(NEW.receipt_uid,(SELECT value FROM app_meta WHERE key='receipt_epoch'));
END;
CREATE TRIGGER immutable_epoch BEFORE UPDATE ON receipt_epochs BEGIN SELECT RAISE(ABORT,'immutable epoch'); END;
CREATE TRIGGER immutable_epoch_delete BEFORE DELETE ON receipt_epochs BEGIN SELECT RAISE(ABORT,'immutable epoch'); END;
CREATE TRIGGER immutable_epoch_replace BEFORE INSERT ON receipt_epochs
WHEN EXISTS(SELECT 1 FROM receipt_epochs WHERE receipt_uid=NEW.receipt_uid)
BEGIN SELECT RAISE(ABORT,'immutable epoch'); END;
