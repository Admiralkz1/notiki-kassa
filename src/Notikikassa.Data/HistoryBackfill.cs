using System.Collections.Generic;
using System.Linq;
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

        private class Item { public string At; public int Order; public string Type; public long Id; }

        public int Run()
        {
            var added = 0;
            using (var c = _db.Open())
            using (var tx = c.BeginTransaction())
            {
                var items = new List<Item>();
                void Load(string sql, string type, int order)
                {
                    using (var cmd = Sql.Cmd(c, sql, "@t", type))
                    using (var r = cmd.ExecuteReader())
                        while (r.Read()) items.Add(new Item { Id = r.GetInt64(0), At = r.GetString(1), Type = type, Order = order });
                }
                const string missing = " AND NOT EXISTS (SELECT 1 FROM sync_outbox o WHERE o.event_type=@t AND o.entity_uid=x.uid)";
                // Порядок внутри одного момента: открытие → продажа → движение → возврат → закрытие.
                Load("SELECT x.id, x.opened_at FROM kassa_shifts x WHERE 1=1" + missing, SyncEventTypes.ShiftOpened, 0);
                Load("SELECT x.id, x.completed_at FROM sales x WHERE 1=1" + missing, SyncEventTypes.SaleCompleted, 1);
                Load("SELECT x.id, x.created_at FROM kassa_movements x WHERE 1=1" + missing, SyncEventTypes.CashMovementRecorded, 2);
                Load("SELECT x.id, x.created_at FROM refunds x WHERE 1=1" + missing, SyncEventTypes.RefundCreated, 3);
                Load("SELECT x.id, x.closed_at FROM kassa_shifts x WHERE x.status='closed'" + missing, SyncEventTypes.ShiftClosed, 4);

                foreach (var i in items.OrderBy(x => x.At, System.StringComparer.Ordinal).ThenBy(x => x.Order).ThenBy(x => x.Id))
                {
                    switch (i.Type)
                    {
                        case SyncEventTypes.ShiftOpened: SyncEventBuilder.ShiftOpened(c, i.Id, null); break;
                        case SyncEventTypes.SaleCompleted: SyncEventBuilder.Sale(c, i.Id, historical: true); break;
                        case SyncEventTypes.CashMovementRecorded: SyncEventBuilder.CashMovement(c, i.Id); break;
                        case SyncEventTypes.RefundCreated: SyncEventBuilder.Refund(c, i.Id, historical: true); break;
                        case SyncEventTypes.ShiftClosed: SyncEventBuilder.ShiftClosed(c, i.Id, null); break;
                    }
                    added++;
                }
                tx.Commit();
            }
            return added;
        }
    }
}
