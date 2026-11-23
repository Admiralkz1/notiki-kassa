using System;
using System.Data.SQLite;
using System.Globalization;
using Notikikassa.Core;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Services;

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
                    var terminal = Sql.Text(c, "SELECT value FROM app_meta WHERE key = 'terminal_code'");
                    var prefix = SaleNumber.Prefix(localDate, terminal);
                    var last = Sql.Scalar(c, "SELECT COALESCE(MAX(CAST(substr(sale_number, @from) AS INTEGER)),0) FROM sales WHERE sale_number LIKE @p",
                        "@from", prefix.Length + 1, "@p", prefix + "%");
                    sale.SaleNumber = SaleNumber.Format(localDate, (int)last + 1, terminal);
                    if (string.IsNullOrEmpty(sale.Uid)) sale.Uid = Identity.NewUid();

                    using (var cmd = Sql.Cmd(c, "INSERT INTO sales(uid,sale_number,cashier_id,shift_id,subtotal_minor,total_minor,payment_method,status,created_at,completed_at,discount_percent_bp,discount_minor) VALUES(@uid,@n,@u,@sh,@st,@t,@pm,'completed',@c,@cc,@dbp,@dm)",
                        "@uid", sale.Uid, "@n", sale.SaleNumber, "@u", sale.CashierId, "@sh", sale.ShiftId, "@st", sale.Subtotal.Minor, "@t", sale.Total.Minor,
                        "@dbp", sale.DiscountBasisPoints, "@dm", sale.Discount.Minor,
                        "@pm", Method(sale.PaymentMethod), "@c", Db.Iso(sale.CreatedAt), "@cc", Db.Iso(sale.CompletedAt)))
                        cmd.ExecuteNonQuery();
                    sale.Id = Sql.LastId(c);

                    foreach (var i in sale.Items)
                    {
                        if (string.IsNullOrEmpty(i.Uid)) i.Uid = Identity.NewUid();
                        using (var cmd = Sql.Cmd(c, "INSERT INTO sale_items(uid,sale_id,catalog_item_id,item_name_snapshot,item_type_snapshot,sku_snapshot,quantity,unit_price_minor,unit_cost_minor,line_total_minor) VALUES(@uid,@s,@ci,@n,@ty,@sku,@q,@p,@co,@lt)",
                            "@uid", i.Uid, "@s", sale.Id, "@ci", i.CatalogItemId, "@n", i.ItemNameSnapshot, "@ty", i.ItemTypeSnapshot == ItemType.Service ? "service" : "product",
                            "@sku", i.SkuSnapshot, "@q", i.Quantity, "@p", i.UnitPrice.Minor, "@co", i.UnitCost.HasValue ? (object)i.UnitCost.Value.Minor : null, "@lt", i.LineTotal.Minor))
                            cmd.ExecuteNonQuery();
                        i.Id = Sql.LastId(c);
                        i.SaleId = sale.Id;
                    }
                    tx.Commit();
                }
                catch
                {
                    tx.Rollback();
                    sale.Id = 0; sale.SaleNumber = null; sale.Uid = null;
                    foreach (var i in sale.Items) { i.Id = 0; i.Uid = null; }
                    throw;
                }
            }
        }

        public static PaymentMethod ParseMethod(string s)
        {
            switch (s)
            {
                case "cash": return PaymentMethod.Cash;
                case "kaspi": return PaymentMethod.KaspiTransfer;
                case "qr": return PaymentMethod.Qr;
                case "card": return PaymentMethod.Card;
                case "transfer": return PaymentMethod.Transfer;
                default: return PaymentMethod.Other;
            }
        }

        public static string Method(PaymentMethod m)
        {
            switch (m)
            {
                case PaymentMethod.Cash: return "cash";
                case PaymentMethod.KaspiTransfer: return "kaspi";
                case PaymentMethod.Qr: return "qr";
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
            if (string.IsNullOrEmpty(s.Uid)) s.Uid = Identity.NewUid();
            using (var c = _db.Open())
            {
                using (var cmd = Sql.Cmd(c, "INSERT INTO kassa_shifts(uid,cashier_id,opening_amount_minor,opened_at,status) VALUES(@uid,@u,@o,@t,'open')",
                    "@uid", s.Uid, "@u", s.CashierId, "@o", s.OpeningAmount.Minor, "@t", Db.Iso(s.OpenedAt))) cmd.ExecuteNonQuery();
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

        public long AddMovement(CashMovement m)
        {
            if (string.IsNullOrEmpty(m.Uid)) m.Uid = Identity.NewUid();
            using (var c = _db.Open())
            {
                using (var cmd = Sql.Cmd(c, "INSERT INTO kassa_movements(uid,shift_id,user_id,type,amount_minor,reason,created_at) VALUES(@uid,@s,@u,@t,@a,@r,@c)",
                    "@uid", m.Uid, "@s", m.ShiftId, "@u", m.UserId, "@t", m.Type == CashMovementType.CashIn ? "kassa_in" : "kassa_out",
                    "@a", m.Amount.Minor, "@r", m.Reason, "@c", Db.Iso(m.CreatedAt))) cmd.ExecuteNonQuery();
                return Sql.LastId(c);
            }
        }

        public System.Collections.Generic.IList<CashMovement> Movements(long shiftId)
        {
            var list = new System.Collections.Generic.List<CashMovement>();
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, "SELECT id,shift_id,user_id,type,amount_minor,reason,created_at FROM kassa_movements WHERE shift_id=@s ORDER BY created_at,id", "@s", shiftId))
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                    list.Add(new CashMovement
                    {
                        Id = r.GetInt64(0), ShiftId = r.GetInt64(1), UserId = r.GetInt64(2),
                        Type = r.GetString(3) == "kassa_in" ? CashMovementType.CashIn : CashMovementType.CashOut,
                        Amount = new Money(r.GetInt64(4)), Reason = r.GetString(5), CreatedAt = Db.ParseIso(r.GetValue(6))
                    });
            return list;
        }

        public Money MovementsTotal(long shiftId, CashMovementType type)
        {
            using (var c = _db.Open())
                return new Money(Sql.Scalar(c, "SELECT COALESCE(SUM(amount_minor),0) FROM kassa_movements WHERE shift_id=@s AND type=@t",
                    "@s", shiftId, "@t", type == CashMovementType.CashIn ? "kassa_in" : "kassa_out"));
        }

        public Money CashRefundsTotal(long shiftId)
        {
            using (var c = _db.Open())
                return new Money(Sql.Scalar(c, "SELECT COALESCE(SUM(amount_minor),0) FROM refunds WHERE shift_id=@s AND payment_method='cash'", "@s", shiftId));
        }

        public System.Collections.Generic.IList<Shift> ListAll()
        {
            var list = new System.Collections.Generic.List<Shift>();
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, "SELECT id,cashier_id,opening_amount_minor,expected_closing_amount_minor,actual_closing_amount_minor,difference_minor,opened_at,closed_at,status FROM kassa_shifts ORDER BY opened_at DESC,id DESC"))
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                    list.Add(new Shift
                    {
                        Id = r.GetInt64(0), CashierId = r.GetInt64(1), OpeningAmount = new Money(r.GetInt64(2)),
                        ExpectedClosingAmount = r.IsDBNull(3) ? (Money?)null : new Money(r.GetInt64(3)),
                        ActualClosingAmount = r.IsDBNull(4) ? (Money?)null : new Money(r.GetInt64(4)),
                        Difference = r.IsDBNull(5) ? (Money?)null : new Money(r.GetInt64(5)),
                        OpenedAt = Db.ParseIso(r.GetValue(6)), ClosedAt = r.IsDBNull(7) ? (DateTime?)null : Db.ParseIso(r.GetValue(7)),
                        Status = r.GetString(8) == "open" ? ShiftStatus.Open : ShiftStatus.Closed
                    });
            return list;
        }

        public Money CashSalesTotal(long shiftId)
        {
            using (var c = _db.Open())
                return new Money(Sql.Scalar(c, "SELECT COALESCE(SUM(total_minor),0) FROM sales WHERE shift_id=@s AND payment_method='cash' AND status='completed'", "@s", shiftId));
        }
    }
}
