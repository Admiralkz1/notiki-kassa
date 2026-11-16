using System;
using System.Data.SQLite;
using System.Globalization;
using Notikikassa.Core;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;

namespace Notikikassa.Data
{
    public class SaleRepository : ISaleRepository
    {
        private readonly Db _db;
        public SaleRepository(Db db) { _db = db; }

        public void CreateCompleted(Sale sale)
        {
            using (var c = _db.Open())
            using (var tx = c.BeginTransaction())
            {
                try
                {
                    // Номер считаем внутри транзакции по локальной дате кассы; UNIQUE(sale_number) — страховка.
                    var localDate = sale.CreatedAt.ToLocalTime();
                    var prefix = SaleNumber.Prefix(localDate);
                    var last = Sql.Scalar(c, "SELECT COALESCE(MAX(CAST(substr(sale_number, @from) AS INTEGER)),0) FROM sales WHERE sale_number LIKE @p",
                        "@from", prefix.Length + 1, "@p", prefix + "%");
                    sale.SaleNumber = SaleNumber.Format(localDate, (int)last + 1);

                    using (var cmd = Sql.Cmd(c, "INSERT INTO sales(sale_number,cashier_id,shift_id,subtotal_minor,total_minor,payment_method,status,created_at,completed_at) VALUES(@n,@u,@sh,@st,@t,@pm,'completed',@c,@cc)",
                        "@n", sale.SaleNumber, "@u", sale.CashierId, "@sh", sale.ShiftId, "@st", sale.Subtotal.Minor, "@t", sale.Total.Minor,
                        "@pm", Method(sale.PaymentMethod), "@c", Db.Iso(sale.CreatedAt), "@cc", Db.Iso(sale.CompletedAt)))
                        cmd.ExecuteNonQuery();
                    sale.Id = Sql.LastId(c);

                    foreach (var i in sale.Items)
                    {
                        using (var cmd = Sql.Cmd(c, "INSERT INTO sale_items(sale_id,catalog_item_id,item_name_snapshot,item_type_snapshot,sku_snapshot,quantity,unit_price_minor,unit_cost_minor,line_total_minor) VALUES(@s,@ci,@n,@ty,@sku,@q,@p,@co,@lt)",
                            "@s", sale.Id, "@ci", i.CatalogItemId, "@n", i.ItemNameSnapshot, "@ty", i.ItemTypeSnapshot == ItemType.Service ? "service" : "product",
                            "@sku", i.SkuSnapshot, "@q", i.Quantity, "@p", i.UnitPrice.Minor, "@co", i.UnitCost.HasValue ? (object)i.UnitCost.Value.Minor : null, "@lt", i.LineTotal.Minor))
                            cmd.ExecuteNonQuery();
                        i.SaleId = sale.Id;
                    }
                    tx.Commit();
                }
                catch
                {
                    tx.Rollback();
                    sale.Id = 0; sale.SaleNumber = null;
                    throw;
                }
            }
        }

        public static string Method(PaymentMethod m)
        {
            switch (m)
            {
                case PaymentMethod.Cash: return "cash";
                case PaymentMethod.Card: return "card";
                case PaymentMethod.Transfer: return "transfer";
                default: return "other";
            }
        }
    }

    public class ShiftRepository : IShiftRepository
    {
        private readonly Db _db;
        public ShiftRepository(Db db) { _db = db; }

        public Shift GetOpenForUser(long userId)
        {
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, "SELECT id,cashier_id,opening_amount_minor,opened_at FROM kassa_shifts WHERE cashier_id=@u AND status='open'", "@u", userId))
            using (var r = cmd.ExecuteReader())
                return r.Read()
                    ? new Shift { Id = r.GetInt64(0), CashierId = r.GetInt64(1), OpeningAmount = new Money(r.GetInt64(2)), OpenedAt = Db.ParseIso(r.GetValue(3)), Status = ShiftStatus.Open }
                    : null;
        }

        public long Insert(Shift s)
        {
            using (var c = _db.Open())
            {
                using (var cmd = Sql.Cmd(c, "INSERT INTO kassa_shifts(cashier_id,opening_amount_minor,opened_at,status) VALUES(@u,@o,@t,'open')",
                    "@u", s.CashierId, "@o", s.OpeningAmount.Minor, "@t", Db.Iso(s.OpenedAt))) cmd.ExecuteNonQuery();
                return Sql.LastId(c);
            }
        }

        public void Close(Shift s)
        {
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, "UPDATE kassa_shifts SET expected_closing_amount_minor=@e,actual_closing_amount_minor=@a,difference_minor=@d,closed_at=@t,status='closed' WHERE id=@id AND status='open'",
                "@e", s.ExpectedClosingAmount.Value.Minor, "@a", s.ActualClosingAmount.Value.Minor, "@d", s.Difference.Value.Minor, "@t", Db.Iso(s.ClosedAt.Value), "@id", s.Id))
            {
                if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Смена уже закрыта.");
            }
        }

        public Money CashSalesTotal(long shiftId)
        {
            using (var c = _db.Open())
                return new Money(Sql.Scalar(c, "SELECT COALESCE(SUM(total_minor),0) FROM sales WHERE shift_id=@s AND payment_method='cash' AND status='completed'", "@s", shiftId));
        }
    }
}
