-- Основа для объединения данных нескольких касс (без самого обмена).
-- 1) Идентичность этой базы/кассы хранится в БД и поэтому едет вместе с резервными копиями и восстановлением.
-- 2) Каждая запись получает глобально уникальный uid; целочисленные id и связи не меняются.
-- 3) Операционные записи помнят, с какой кассы они пришли (terminal_code; NULL — код не был задан).
CREATE TABLE app_meta (
  key TEXT PRIMARY KEY,
  value TEXT NOT NULL
);
INSERT INTO app_meta(key, value) VALUES ('database_id', lower(hex(randomblob(16))));
INSERT INTO app_meta(key, value) VALUES ('terminal_code', '');
INSERT INTO app_meta(key, value) VALUES ('branch_name', '');

ALTER TABLE users ADD COLUMN uid TEXT;
ALTER TABLE categories ADD COLUMN uid TEXT;
ALTER TABLE catalog_items ADD COLUMN uid TEXT;
ALTER TABLE kassa_shifts ADD COLUMN uid TEXT;
ALTER TABLE kassa_movements ADD COLUMN uid TEXT;
ALTER TABLE sales ADD COLUMN uid TEXT;
ALTER TABLE sale_items ADD COLUMN uid TEXT;
ALTER TABLE refunds ADD COLUMN uid TEXT;
ALTER TABLE refund_items ADD COLUMN uid TEXT;
ALTER TABLE kassa_shifts ADD COLUMN terminal_code TEXT;
ALTER TABLE kassa_movements ADD COLUMN terminal_code TEXT;
ALTER TABLE sales ADD COLUMN terminal_code TEXT;
ALTER TABLE refunds ADD COLUMN terminal_code TEXT;

UPDATE users SET uid = lower(hex(randomblob(16))) WHERE uid IS NULL;
UPDATE categories SET uid = lower(hex(randomblob(16))) WHERE uid IS NULL;
UPDATE catalog_items SET uid = lower(hex(randomblob(16))) WHERE uid IS NULL;
UPDATE kassa_shifts SET uid = lower(hex(randomblob(16))) WHERE uid IS NULL;
UPDATE kassa_movements SET uid = lower(hex(randomblob(16))) WHERE uid IS NULL;
UPDATE sales SET uid = lower(hex(randomblob(16))) WHERE uid IS NULL;
UPDATE sale_items SET uid = lower(hex(randomblob(16))) WHERE uid IS NULL;
UPDATE refunds SET uid = lower(hex(randomblob(16))) WHERE uid IS NULL;
UPDATE refund_items SET uid = lower(hex(randomblob(16))) WHERE uid IS NULL;

CREATE UNIQUE INDEX ux_users_uid ON users(uid);
CREATE UNIQUE INDEX ux_categories_uid ON categories(uid);
CREATE UNIQUE INDEX ux_catalog_items_uid ON catalog_items(uid);
CREATE UNIQUE INDEX ux_kassa_shifts_uid ON kassa_shifts(uid);
CREATE UNIQUE INDEX ux_kassa_movements_uid ON kassa_movements(uid);
CREATE UNIQUE INDEX ux_sales_uid ON sales(uid);
CREATE UNIQUE INDEX ux_sale_items_uid ON sale_items(uid);
CREATE UNIQUE INDEX ux_refunds_uid ON refunds(uid);
CREATE UNIQUE INDEX ux_refund_items_uid ON refund_items(uid);

-- Страховка: запись, добавленная в обход репозиториев, всё равно получит uid (и код кассы для операционных таблиц).
CREATE TRIGGER trg_users_ids AFTER INSERT ON users WHEN NEW.uid IS NULL BEGIN UPDATE users SET uid = lower(hex(randomblob(16))) WHERE id = NEW.id; END;
CREATE TRIGGER trg_categories_ids AFTER INSERT ON categories WHEN NEW.uid IS NULL BEGIN UPDATE categories SET uid = lower(hex(randomblob(16))) WHERE id = NEW.id; END;
CREATE TRIGGER trg_catalog_items_ids AFTER INSERT ON catalog_items WHEN NEW.uid IS NULL BEGIN UPDATE catalog_items SET uid = lower(hex(randomblob(16))) WHERE id = NEW.id; END;
CREATE TRIGGER trg_kassa_shifts_ids AFTER INSERT ON kassa_shifts WHEN NEW.uid IS NULL OR NEW.terminal_code IS NULL BEGIN UPDATE kassa_shifts SET uid = COALESCE(uid, lower(hex(randomblob(16)))), terminal_code = COALESCE(terminal_code, NULLIF((SELECT value FROM app_meta WHERE key = 'terminal_code'), '')) WHERE id = NEW.id; END;
CREATE TRIGGER trg_kassa_movements_ids AFTER INSERT ON kassa_movements WHEN NEW.uid IS NULL OR NEW.terminal_code IS NULL BEGIN UPDATE kassa_movements SET uid = COALESCE(uid, lower(hex(randomblob(16)))), terminal_code = COALESCE(terminal_code, NULLIF((SELECT value FROM app_meta WHERE key = 'terminal_code'), '')) WHERE id = NEW.id; END;
CREATE TRIGGER trg_sales_ids AFTER INSERT ON sales WHEN NEW.uid IS NULL OR NEW.terminal_code IS NULL BEGIN UPDATE sales SET uid = COALESCE(uid, lower(hex(randomblob(16)))), terminal_code = COALESCE(terminal_code, NULLIF((SELECT value FROM app_meta WHERE key = 'terminal_code'), '')) WHERE id = NEW.id; END;
CREATE TRIGGER trg_sale_items_ids AFTER INSERT ON sale_items WHEN NEW.uid IS NULL BEGIN UPDATE sale_items SET uid = lower(hex(randomblob(16))) WHERE id = NEW.id; END;
CREATE TRIGGER trg_refunds_ids AFTER INSERT ON refunds WHEN NEW.uid IS NULL OR NEW.terminal_code IS NULL BEGIN UPDATE refunds SET uid = COALESCE(uid, lower(hex(randomblob(16)))), terminal_code = COALESCE(terminal_code, NULLIF((SELECT value FROM app_meta WHERE key = 'terminal_code'), '')) WHERE id = NEW.id; END;
CREATE TRIGGER trg_refund_items_ids AFTER INSERT ON refund_items WHEN NEW.uid IS NULL BEGIN UPDATE refund_items SET uid = lower(hex(randomblob(16))) WHERE id = NEW.id; END;
