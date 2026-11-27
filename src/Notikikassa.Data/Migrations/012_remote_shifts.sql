-- Удалённые команды владельца и безопасное закрытие смены (план интеграции 7.1–7.5; шаг 1.4b).
-- opened_via: local | remote; close_mode: counted_local | owner_counted | forced_unverified (NULL у смен до этой версии = counted_local).
-- Закрытие без пересчёта хранит фактическую сумму и расхождение пустыми: ожидаемая сумма не подставляется (Р16).
ALTER TABLE kassa_shifts ADD COLUMN opened_via TEXT NOT NULL DEFAULT 'local';
ALTER TABLE kassa_shifts ADD COLUMN opened_command_uid TEXT;
ALTER TABLE kassa_shifts ADD COLUMN close_mode TEXT;
ALTER TABLE kassa_shifts ADD COLUMN closed_by_user_id INTEGER REFERENCES users(id);
ALTER TABLE kassa_shifts ADD COLUMN close_reason TEXT;
ALTER TABLE kassa_shifts ADD COLUMN closed_command_uid TEXT;

-- Запрос закрытия: пока он активен (не отменён) и смена открыта, продажи, возвраты, внесения и изъятия в ней запрещены.
CREATE TABLE shift_close_requests (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  uid TEXT NOT NULL UNIQUE,
  shift_id INTEGER NOT NULL REFERENCES kassa_shifts(id),
  requested_at TEXT NOT NULL,
  requested_via TEXT NOT NULL CHECK (requested_via IN ('remote','local')),
  command_uid TEXT,
  initiator TEXT,
  cancelled_at TEXT
);
CREATE UNIQUE INDEX ux_close_request_active ON shift_close_requests(shift_id) WHERE cancelled_at IS NULL;

-- Пересчёт наличных после закрытия без пересчёта (shift.count_recorded). Исходное закрытие не меняется.
CREATE TABLE shift_counts (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  uid TEXT NOT NULL UNIQUE,
  shift_id INTEGER NOT NULL REFERENCES kassa_shifts(id),
  actual_amount_minor INTEGER NOT NULL CHECK (actual_amount_minor >= 0),
  difference_minor INTEGER NOT NULL,
  counted_by_user_id INTEGER NOT NULL REFERENCES users(id),
  counted_at TEXT NOT NULL
);

-- Полученные команды CRM: повторно полученная команда не выполняется второй раз (план 7.1).
CREATE TABLE remote_commands (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  command_uid TEXT NOT NULL UNIQUE,
  type TEXT NOT NULL,
  status TEXT NOT NULL CHECK (status IN ('waiting','completed','rejected','failed','expired')),
  received_at TEXT NOT NULL,
  finished_at TEXT,
  result_code TEXT,
  result TEXT,
  event_uid TEXT,
  reported INTEGER NOT NULL DEFAULT 0
);

-- До какого номера касса применила события CRM при последней сверке (отправляется в heartbeat).
INSERT INTO app_meta(key, value) VALUES ('reconciled_max_seq', '0');
