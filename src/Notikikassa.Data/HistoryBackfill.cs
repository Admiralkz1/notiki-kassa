using System.Data.SQLite;
using System.Collections.Generic;
using Notikikassa.Core.Sync;

namespace Notikikassa.Data
{
    /// <summary>
    /// Выгрузка всей истории при первой регистрации в CRM (решение Р7, план 6.3): события для смен, продаж, возвратов
    /// и движений наличных, у которых ещё нет события в очереди. Порядок — хронологический; номера seq идут после уже
    /// существующих событий. Повторный запуск ничего не дублирует (уникальная пара тип + uid записи).
    /// Кто закрыл старую смену, не записано — в событии закрытия closed_by_uid пустой.
    /// </summary>
    public class HistoryBackfill : IHistoryBackfill
    {
        private readonly Db _db;
        public HistoryBackfill(Db db) { _db = db; }

        internal const int BatchSize = 128;

        public int Run()
        {
            var added = 0;
            using (var c = _db.Open())
            using (var tx = c.BeginTransaction())
            {
                SnapshotMissingEvents(c);
                var batch = new List<(string Type, long Id)>(BatchSize);
                long cursor = 0;
                while (true)
                {
                    batch.Clear();
                    using (var cmd = Sql.Cmd(c, "SELECT rowid, kind, record_id FROM temp.pending_history WHERE rowid > @cursor ORDER BY rowid LIMIT @size",
                        "@cursor", cursor, "@size", BatchSize))
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            cursor = reader.GetInt64(0);
                            batch.Add((reader.GetString(1), reader.GetInt64(2)));
                        }
                    }
                    if (batch.Count == 0) break;
                    foreach (var item in batch)
                    {
                        EnqueueHistorical(c, item.Type, item.Id);
                        added++;
                    }
                }
                using (var cmd = Sql.Cmd(c, "DROP TABLE temp.pending_history")) cmd.ExecuteNonQuery();
                tx.Commit();
            }
            return added;
        }

        private static void SnapshotMissingEvents(SQLiteConnection c)
        {
            // Materialize only missing keys in connection-local SQLite storage. rowid is
            // assigned in SELECT order. The outbox can then grow without shifting pages.
            const string snapshot = @"
            CREATE TEMP TABLE pending_history AS
            SELECT kind, record_id FROM (
                SELECT @opened AS kind, id AS record_id, opened_at AS moment, 0 AS priority, uid FROM kassa_shifts
                UNION ALL SELECT @sale, id, completed_at, 1, uid FROM sales
                UNION ALL SELECT @cash, id, created_at, 2, uid FROM kassa_movements
                UNION ALL SELECT @refund, id, created_at, 3, uid FROM refunds
                UNION ALL SELECT @closed, id, closed_at, 4, uid FROM kassa_shifts WHERE status='closed'
            ) x
            WHERE NOT EXISTS (SELECT 1 FROM sync_outbox o WHERE o.event_type=x.kind AND o.entity_uid=x.uid)
            ORDER BY moment COLLATE BINARY, priority, record_id";
            using (var cmd = Sql.Cmd(c, snapshot,
                "@opened", SyncEventTypes.ShiftOpened, "@sale", SyncEventTypes.SaleCompleted,
                "@cash", SyncEventTypes.CashMovementRecorded, "@refund", SyncEventTypes.RefundCreated,
                "@closed", SyncEventTypes.ShiftClosed))
                cmd.ExecuteNonQuery();
        }

        internal static void EnqueueHistorical(SQLiteConnection c, string type, long id)
        {
            switch (type)
            {
                case SyncEventTypes.ShiftOpened: SyncEventBuilder.ShiftOpened(c, id, null); break;
                case SyncEventTypes.SaleCompleted: SyncEventBuilder.Sale(c, id, historical: true); break;
                case SyncEventTypes.CashMovementRecorded: SyncEventBuilder.CashMovement(c, id); break;
                case SyncEventTypes.RefundCreated: SyncEventBuilder.Refund(c, id, historical: true); break;
                case SyncEventTypes.ShiftClosed: SyncEventBuilder.ShiftClosed(c, id, null); break;
                default: throw new System.InvalidOperationException("Неизвестный тип события истории.");
            }
        }
    }
}
