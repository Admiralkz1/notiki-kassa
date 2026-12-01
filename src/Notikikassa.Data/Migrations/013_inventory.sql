-- Склад (backlog2 п.19.3, docs/SYNC_EVENTS.md v2).
-- Остаток кассе присылает CRM снимком по своему филиалу; здесь он только хранится и показывается, править его на кассе нельзя.
-- Снимок знает, по какое событие этой кассы остаток уже учтён (through_seq): продажи позже этого номера кассa вычитает сама,
-- чтобы остаток уменьшался сразу после продажи и не вычитался второй раз, когда придёт снимок с уже учтённой продажей.
CREATE TABLE stock_snapshots (
  item_uid TEXT NOT NULL PRIMARY KEY,
  unit TEXT NOT NULL DEFAULT 'шт',
  managed INTEGER NOT NULL DEFAULT 0,
  known INTEGER NOT NULL DEFAULT 0,
  on_hand INTEGER NOT NULL DEFAULT 0,
  threshold INTEGER,
  through_seq INTEGER NOT NULL DEFAULT 0,
  received_at TEXT NOT NULL
);
-- Вернуть ли товар строки возврата на склад (решение кассира; возврат денег — это не возврат товара). Старые возвраты: нет.
ALTER TABLE refund_items ADD COLUMN restock INTEGER NOT NULL DEFAULT 0;
