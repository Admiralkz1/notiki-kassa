-- Каталог и сотрудники под управлением CRM (план интеграции 5.1, 6.6, 8.2; шаг 1.4).
-- managed_by_crm — запись пришла из CRM или подтверждена ею; правится только в CRM.
-- needs_pin — сотрудник из CRM, которому локальный владелец ещё не задал PIN: войти нельзя (Р6, PIN в CRM не хранится).
ALTER TABLE users ADD COLUMN managed_by_crm INTEGER NOT NULL DEFAULT 0;
ALTER TABLE users ADD COLUMN needs_pin INTEGER NOT NULL DEFAULT 0;
ALTER TABLE categories ADD COLUMN managed_by_crm INTEGER NOT NULL DEFAULT 0;
ALTER TABLE catalog_items ADD COLUMN managed_by_crm INTEGER NOT NULL DEFAULT 0;

-- Позиция этой кассы, которую владелец в CRM объединил с центральной (catalog_alias). Локальная позиция отключается,
-- прошлые продажи по-прежнему ссылаются на неё (история не переписывается); продаётся центральная.
CREATE TABLE catalog_item_aliases (
  local_uid TEXT PRIMARY KEY,
  item_uid TEXT NOT NULL,
  received_at TEXT NOT NULL
);

-- Подробности записи аудита (JSON): например, сколько изменений пришло из CRM или кто инициировал удалённое действие.
ALTER TABLE audit_log ADD COLUMN details TEXT;

INSERT INTO app_meta(key, value) VALUES ('change_cursor', '0');
INSERT INTO app_meta(key, value) VALUES ('catalog_managed', '0');
INSERT INTO app_meta(key, value) VALUES ('crm_import_sent', '0');
