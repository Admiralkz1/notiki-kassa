-- Reference model for an EMPTY disposable SQLite database only.
-- Not a Kassa migration. Production adds document/user FKs and the audit outbox.
PRAGMA foreign_keys = ON;

CREATE TABLE receipt_print_requests (
    request_uid TEXT PRIMARY KEY NOT NULL,
    receipt_uid TEXT NOT NULL,
    actor_uid TEXT NOT NULL,
    issuer TEXT NOT NULL CHECK (issuer IN ('crm','kassa')),
    installation_uid TEXT NOT NULL,
    channel TEXT NOT NULL CHECK (channel IN ('browser','wpf','pdf')),
    width_mm INTEGER NOT NULL CHECK (width_mm IN (58,80)),
    requested_at TEXT NOT NULL,
    intent_hash TEXT NOT NULL,
    kind TEXT NOT NULL CHECK (kind IN ('original','copy','pdf')),
    UNIQUE (request_uid, receipt_uid),
    CHECK ((kind = 'pdf') = (channel = 'pdf')),
    CHECK (kind <> 'original' OR
        (issuer = 'kassa' AND channel = 'wpf' AND substr(receipt_uid,1,3) IN ('ks-','kr-')) OR
        (issuer = 'crm' AND channel = 'browser' AND substr(receipt_uid,1,3) IN ('cs-','cr-')))
);
CREATE UNIQUE INDEX one_original_request ON receipt_print_requests(receipt_uid)
    WHERE kind = 'original';

CREATE TABLE receipt_original_claims (
    receipt_uid TEXT PRIMARY KEY NOT NULL,
    request_uid TEXT NOT NULL UNIQUE,
    FOREIGN KEY (request_uid, receipt_uid) REFERENCES receipt_print_requests(request_uid, receipt_uid)
);
CREATE TRIGGER only_original BEFORE INSERT ON receipt_original_claims
WHEN NOT EXISTS (SELECT 1 FROM receipt_print_requests
    WHERE request_uid = NEW.request_uid AND receipt_uid = NEW.receipt_uid AND kind = 'original')
BEGIN
    SELECT RAISE(ABORT, 'original request required');
END;

CREATE TABLE receipt_print_results (
    request_uid TEXT PRIMARY KEY NOT NULL REFERENCES receipt_print_requests(request_uid),
    finished_at TEXT NOT NULL,
    outcome TEXT NOT NULL CHECK (outcome IN ('submitted','cancelled','failed','unknown')),
    error_code TEXT
);
