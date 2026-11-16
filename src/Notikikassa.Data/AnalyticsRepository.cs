using System;
using System.Collections.Generic;
using Notikikassa.Core;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;

namespace Notikikassa.Data
{
    /// <summary>Плоские «факты» для отчётов; все агрегаты считает AnalyticsService в Core.</summary>
    public class AnalyticsRepository : IAnalyticsRepository
    {
        private readonly Db _db;
        public AnalyticsRepository(Db db) { _db = db; }

        public IList<SaleLineFact> SaleLines(DateRange range)
        {
            var list = new List<SaleLineFact>();
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, @"SELECT s.id, s.created_at, s.cashier_id, s.payment_method,
                                                 si.catalog_item_id, si.item_name_snapshot, ci.category_id, cat.name,
                                                 si.quantity, si.line_total_minor, si.unit_cost_minor,
                                                 si.quantity * si.unit_price_minor - si.line_total_minor
                                          FROM sales s
                                          JOIN sale_items si ON si.sale_id = s.id
                                          JOIN catalog_items ci ON ci.id = si.catalog_item_id
                                          JOIN categories cat ON cat.id = ci.category_id
                                          WHERE s.status = 'completed' AND s.created_at >= @from AND s.created_at < @to
                                          ORDER BY s.created_at, s.id, si.id",
                "@from", Db.Iso(range.FromUtc), "@to", Db.Iso(range.ToUtc)))
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                    list.Add(new SaleLineFact
                    {
                        SaleId = r.GetInt64(0), CreatedAt = Db.ParseIso(r.GetValue(1)), CashierId = r.GetInt64(2),
                        Method = SaleRepository.ParseMethod(r.GetString(3)), ItemId = r.GetInt64(4), ItemName = r.GetString(5),
                        CategoryId = r.GetInt64(6), CategoryName = r.GetString(7), Quantity = r.GetInt32(8),
                        LineTotal = new Money(r.GetInt64(9)), UnitCost = r.IsDBNull(10) ? (Money?)null : new Money(r.GetInt64(10)),
                        Discount = new Money(r.GetInt64(11))
                    });
            return list;
        }

        public IList<RefundLineFact> RefundLines(DateRange range)
        {
            var list = new List<RefundLineFact>();
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, @"SELECT rf.id, rf.original_sale_id, rf.created_at, s.cashier_id, rf.payment_method,
                                                 si.catalog_item_id, si.item_name_snapshot, ci.category_id, cat.name,
                                                 ri.quantity, ri.amount_minor, si.unit_cost_minor
                                          FROM refunds rf
                                          JOIN refund_items ri ON ri.refund_id = rf.id
                                          JOIN sale_items si ON si.id = ri.sale_item_id
                                          JOIN sales s ON s.id = rf.original_sale_id
                                          JOIN catalog_items ci ON ci.id = si.catalog_item_id
                                          JOIN categories cat ON cat.id = ci.category_id
                                          WHERE rf.created_at >= @from AND rf.created_at < @to
                                          ORDER BY rf.created_at, rf.id, ri.id",
                "@from", Db.Iso(range.FromUtc), "@to", Db.Iso(range.ToUtc)))
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                    list.Add(new RefundLineFact
                    {
                        RefundId = r.GetInt64(0), SaleId = r.GetInt64(1), CreatedAt = Db.ParseIso(r.GetValue(2)), SaleCashierId = r.GetInt64(3),
                        Method = SaleRepository.ParseMethod(r.GetString(4)), ItemId = r.GetInt64(5), ItemName = r.GetString(6),
                        CategoryId = r.GetInt64(7), CategoryName = r.GetString(8), Quantity = r.GetInt32(9),
                        Amount = new Money(r.GetInt64(10)), UnitCost = r.IsDBNull(11) ? (Money?)null : new Money(r.GetInt64(11))
                    });
            return list;
        }
    }
}
