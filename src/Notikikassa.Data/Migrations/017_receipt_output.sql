CREATE TABLE receipt_print_requests (
 request_uid TEXT PRIMARY KEY NOT NULL,
 receipt_uid TEXT NOT NULL REFERENCES receipt_documents(receipt_uid),
 actor_uid TEXT NOT NULL, installation_uid TEXT NOT NULL,
 issuer TEXT NOT NULL CHECK(issuer='kassa'),
 channel TEXT NOT NULL, width_mm INTEGER NOT NULL CHECK(width_mm IN (58,80)),
 requested_at TEXT NOT NULL, intent_hash TEXT NOT NULL,
 kind TEXT NOT NULL CHECK((channel='wpf' AND kind IN ('copy','original')) OR (channel='pdf' AND kind='pdf')),
 UNIQUE(request_uid, receipt_uid)
);
CREATE UNIQUE INDEX one_original ON receipt_print_requests(receipt_uid) WHERE kind='original';
CREATE TABLE receipt_original_claims (
 receipt_uid TEXT PRIMARY KEY NOT NULL, request_uid TEXT UNIQUE NOT NULL,
 FOREIGN KEY(request_uid,receipt_uid) REFERENCES receipt_print_requests(request_uid,receipt_uid)
);
CREATE TABLE receipt_print_results (
 request_uid TEXT PRIMARY KEY NOT NULL REFERENCES receipt_print_requests(request_uid),
 finished_at TEXT NOT NULL, outcome TEXT NOT NULL CHECK(outcome IN ('submitted','cancelled','failed','unknown')),
 error_code TEXT
);
CREATE TABLE receipt_print_outbox (
 event_uid TEXT PRIMARY KEY NOT NULL, request_uid TEXT NOT NULL REFERENCES receipt_print_requests(request_uid),
 phase TEXT NOT NULL CHECK(phase IN ('requested','result')), UNIQUE(request_uid,phase)
);
CREATE TRIGGER receipt_print_requests_UPDATE BEFORE UPDATE ON receipt_print_requests BEGIN SELECT RAISE(ABORT,'immutable print history'); END;
CREATE TRIGGER receipt_print_requests_DELETE BEFORE DELETE ON receipt_print_requests BEGIN SELECT RAISE(ABORT,'immutable print history'); END;
CREATE TRIGGER receipt_original_claims_UPDATE BEFORE UPDATE ON receipt_original_claims BEGIN SELECT RAISE(ABORT,'immutable print history'); END;
CREATE TRIGGER receipt_original_claims_DELETE BEFORE DELETE ON receipt_original_claims BEGIN SELECT RAISE(ABORT,'immutable print history'); END;
CREATE TRIGGER receipt_print_results_UPDATE BEFORE UPDATE ON receipt_print_results BEGIN SELECT RAISE(ABORT,'immutable print history'); END;
CREATE TRIGGER receipt_print_results_DELETE BEFORE DELETE ON receipt_print_results BEGIN SELECT RAISE(ABORT,'immutable print history'); END;
CREATE TRIGGER prevent_request_replace BEFORE INSERT ON receipt_print_requests
WHEN EXISTS(SELECT 1 FROM receipt_print_requests WHERE request_uid=NEW.request_uid OR
(kind='original' AND NEW.kind='original' AND receipt_uid=NEW.receipt_uid))
BEGIN SELECT RAISE(ABORT,'duplicate print request'); END;
CREATE TRIGGER prevent_result_replace BEFORE INSERT ON receipt_print_results
WHEN EXISTS(SELECT 1 FROM receipt_print_results WHERE request_uid=NEW.request_uid)
BEGIN SELECT RAISE(ABORT,'duplicate print result'); END;
CREATE TRIGGER validate_original BEFORE INSERT ON receipt_original_claims
WHEN NOT EXISTS(SELECT 1 FROM receipt_print_requests WHERE request_uid=NEW.request_uid AND kind='original' AND receipt_uid=NEW.receipt_uid)
OR EXISTS(SELECT 1 FROM receipt_original_claims WHERE request_uid=NEW.request_uid OR receipt_uid=NEW.receipt_uid)
BEGIN SELECT RAISE(ABORT,'invalid original claim'); END;
