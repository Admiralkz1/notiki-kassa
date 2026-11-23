-- Очередь событий для отправки в CRM (Outbox). Событие пишется В ТОЙ ЖЕ транзакции, что и операция и её аудит:
-- операция без события (или событие без операции) невозможны. Очередь копится и без подключения к CRM.
-- seq — монотонный номер события этой кассы; берётся из счётчика app_meta.outbox_last_seq (а не MAX(seq)),
-- чтобы удаление старых подтверждённых событий не приводило к повторному использованию номеров.
-- event_uid — уникальный идентификатор КАЖДОГО события (а не тип + uid записи).
-- (event_type, entity_uid) уникальны: каждое событие создаёт ровно одну новую запись со своим uid.
CREATE TABLE sync_outbox (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  seq INTEGER NOT NULL UNIQUE CHECK (seq > 0),
  event_uid TEXT NOT NULL UNIQUE,
  event_type TEXT NOT NULL,
  schema_version INTEGER NOT NULL CHECK (schema_version > 0),
  entity_uid TEXT NOT NULL,
  user_uid TEXT,
  occurred_at TEXT NOT NULL,
  payload TEXT NOT NULL,
  payload_sha256 TEXT NOT NULL,
  status TEXT NOT NULL DEFAULT 'pending' CHECK (status IN ('pending','acked','rejected')),
  attempts INTEGER NOT NULL DEFAULT 0 CHECK (attempts >= 0),
  next_attempt_at TEXT,
  last_error TEXT,
  acked_at TEXT,
  created_at TEXT NOT NULL
);
CREATE INDEX ix_outbox_pending ON sync_outbox(status, seq);
CREATE UNIQUE INDEX ux_outbox_entity ON sync_outbox(event_type, entity_uid);
INSERT INTO app_meta(key, value) VALUES ('outbox_last_seq', '0');
