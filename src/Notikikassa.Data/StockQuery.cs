using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;

namespace Notikikassa.Data
{
    /// <summary>
    /// Остаток, который показывает касса: снимок CRM минус продажи этой кассы, ещё не вошедшие в снимок (их номер события
    /// больше through_seq снимка), плюс товар, возвращённый на склад такими же свежими возвратами. Остаток не хранится
    /// отдельно и не правится: он каждый раз считается из снимка и очереди событий.
    /// </summary>
    public class StockQuery : IStockQuery
    {
        private readonly Db _db;
        public StockQuery(Db db) { _db = db; }

        // Центральный uid позиции: у карточки, слитой с центральной, это uid из алиаса.
        private const string Central = "COALESCE((SELECT a.item_uid FROM catalog_item_aliases a WHERE a.local_uid = {0}.uid), {0}.uid)";

        public IDictionary<long, StockInfo> Get(IEnumerable<long> catalogItemIds)
        {
            var ids = (catalogItemIds ?? Enumerable.Empty<long>()).Distinct().ToList();
            var result = new Dictionary<long, StockInfo>();
            if (ids.Count == 0) return result;

            var list = string.Join(",", ids.Select(i => i.ToString(CultureInfo.InvariantCulture)));
            var sql = @"SELECT ci.id, ss.unit, ss.managed, ss.known, ss.on_hand, ss.threshold,
                          COALESCE((SELECT SUM(si.quantity) FROM sale_items si JOIN sales s ON s.id = si.sale_id
                                    JOIN sync_outbox o ON o.entity_uid = s.uid AND o.event_type = 'sale.completed'
                                    JOIN catalog_items c2 ON c2.id = si.catalog_item_id
                                    WHERE " + string.Format(Central, "c2") + @" = ss.item_uid AND o.seq > ss.through_seq), 0),
                          COALESCE((SELECT SUM(ri.quantity) FROM refund_items ri JOIN refunds r ON r.id = ri.refund_id
                                    JOIN sale_items si ON si.id = ri.sale_item_id JOIN catalog_items c2 ON c2.id = si.catalog_item_id
                                    JOIN sync_outbox o ON o.entity_uid = r.uid AND o.event_type = 'refund.created'
                                    WHERE ri.restock = 1 AND " + string.Format(Central, "c2") + @" = ss.item_uid AND o.seq > ss.through_seq), 0)
                          + COALESCE((SELECT SUM(ri.quantity) FROM physical_returns pr JOIN refund_items ri ON ri.id = pr.refund_item_id
                                    JOIN sale_items si ON si.id = ri.sale_item_id JOIN catalog_items c2 ON c2.id = si.catalog_item_id
                                    JOIN sync_outbox o ON o.entity_uid = pr.uid AND o.event_type = 'refund.physical_received'
                                    WHERE " + string.Format(Central, "c2") + @" = ss.item_uid AND o.seq > ss.through_seq), 0)
                        FROM catalog_items ci JOIN stock_snapshots ss ON ss.item_uid = " + string.Format(Central, "ci") + @"
                        WHERE ci.id IN (" + list + ")";

            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, sql))
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                    result[r.GetInt64(0)] = new StockInfo
                    {
                        Unit = r.GetString(1), Managed = r.GetInt64(2) == 1, Known = r.GetInt64(3) == 1,
                        OnHand = (int)(r.GetInt64(4) - r.GetInt64(6) + r.GetInt64(7)),
                        Threshold = r.IsDBNull(5) ? (int?)null : (int)r.GetInt64(5)
                    };
            return result;
        }
    }
}
