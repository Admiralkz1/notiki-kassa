-- Одна физическая касса (денежный ящик) — одна открытая смена (решение владельца Р5).
-- Защита сделана триггерами, а не уникальным индексом: индекс нельзя создать, если в базе от прежней версии
-- уже открыто несколько смен, и программа перестала бы запускаться. Триггер не проверяет существующие строки:
-- такие смены остаются открытыми и закрываются обычным порядком, а новую смену открыть нельзя, пока открыта любая.
-- Программа проверяет то же правило в транзакции открытия; триггер страхует запись в обход программы.
CREATE TRIGGER trg_one_open_shift_insert BEFORE INSERT ON kassa_shifts
WHEN NEW.status = 'open' AND EXISTS (SELECT 1 FROM kassa_shifts WHERE status = 'open')
BEGIN SELECT RAISE(ABORT, 'one_open_shift_per_terminal'); END;

CREATE TRIGGER trg_one_open_shift_update BEFORE UPDATE OF status ON kassa_shifts
WHEN NEW.status = 'open' AND OLD.status <> 'open' AND EXISTS (SELECT 1 FROM kassa_shifts WHERE status = 'open' AND id <> NEW.id)
BEGIN SELECT RAISE(ABORT, 'one_open_shift_per_terminal'); END;
