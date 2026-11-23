using System;
using System.Data.SQLite;
using System.Globalization;
using Notikikassa.Core;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Services;
using Newtonsoft.Json.Linq;

namespace Notikikassa.Data
{
    public class SaleRepository : ISaleRepository
    {
        private readonly Db _db;
        public SaleRepository(Db db) { _db = db; }

        public void CreateCompleted(Sale sale, AuditRecord audit = null)
        {
            using (var c = _db.Open())
            using (var tx = c.BeginTransaction())
            {
                try
                {
                    // Смена перепроверяется внутри транзакции: открыта и принадлежит продавцу (продаёт только тот, на кого открыта смена).
                    if (Sql.Scalar(c, "SELECT COUNT(*) FROM kassa_shifts WHERE id=@s AND cashier_id=@u AND status='open'", "@s", sale.ShiftId, "@u", sale.CashierId) != 1)
                        throw new ValidationException("Смена закрыта. Откройте смену, чтобы оформлять продажи.");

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
                    AuditWriter.Write(c, audit, sale.Id); // в той же транзакции: нет аудита — нет и продажи
                    EnqueueSaleEvent(c, sale);           // и события для CRM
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

        private static void EnqueueSaleEvent(SQLiteConnection c, Sale sale)
        {
            var cashierUid = OutboxWriter.Uid(c, "users", sale.CashierId);
            var items = new JArray();
            foreach (var i in sale.Items)
                items.Add(new JObject
                {
                    ["item_uid"] = i.Uid,
                    ["catalog_item_uid"] = OutboxWriter.Uid(c, "catalog_items", i.CatalogItemId),
                    ["name"] = i.ItemNameSnapshot,
                    ["type"] = i.ItemTypeSnapshot == ItemType.Service ? "service" : "product",
                    ["sku"] = i.SkuSnapshot,
                    ["quantity"] = i.Quantity,
                    ["unit_price"] = i.UnitPrice.Minor,
                    ["unit_cost"] = i.UnitCost.HasValue ? (JToken)i.UnitCost.Value.Minor : JValue.CreateNull(),
                    ["line_total"] = i.LineTotal.Minor
                });
            OutboxWriter.Enqueue(c, SyncEventTypes.SaleCompleted, sale.Uid, cashierUid, sale.CompletedAt, new JObject
            {
                ["sale_uid"] = sale.Uid,
                ["sale_number"] = sale.SaleNumber,
                ["shift_uid"] = OutboxWriter.Uid(c, "kassa_shifts", sale.ShiftId),
                ["cashier_uid"] = cashierUid,
                ["subtotal"] = sale.Subtotal.Minor,
                ["discount_bp"] = sale.DiscountBasisPoints,
                ["discount"] = sale.Discount.Minor,
                ["total"] = sale.Total.Minor,
                ["payment_method"] = Method(sale.PaymentMethod),
                ["completed_at"] = Db.Iso(sale.CompletedAt),
                ["items"] = items
            });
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

        public Shift GetById(long shiftId) => System.Linq.Enumerable.FirstOrDefault(ListWhere("WHERE id=@id", "@id", shiftId));

        public Shift GetOpenForUser(long userId)
        {
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, "SELECT id,cashier_id,opening_amount_minor,opened_at,uid FROM kassa_shifts WHERE cashier_id=@u AND status='open'", "@u", userId))
            using (var r = cmd.ExecuteReader())
                return r.Read()
                    ? new Shift { Id = r.GetInt64(0), CashierId = r.GetInt64(1), OpeningAmount = new Money(r.GetInt64(2)), OpenedAt = Db.ParseIso(r.GetValue(3)), Status = ShiftStatus.Open, Uid = Db.Str(r.GetValue(4)) }
                    : null;
        }

        /// <summary>Открытые смены кассы (при одной смене на кассу — не больше одной; несколько бывает только в базе от прежней версии).</summary>
        public System.Collections.Generic.IList<Shift> ListOpen() => ListWhere("WHERE status='open' ORDER BY opened_at,id");

        public long Insert(Shift s, AuditRecord audit = null)
        {
            if (string.IsNullOrEmpty(s.Uid)) s.Uid = Identity.NewUid();
            using (var c = _db.Open())
            using (var tx = c.BeginTransaction()) // Serializable = BEGIN IMMEDIATE: проверка и запись без вклинивания других записей
            {
                try
                {
                    // Одна касса — одна открытая смена (решение Р5): проверяется внутри транзакции; триггер страхует запись в обход программы.
                    if (Sql.Scalar(c, "SELECT COUNT(*) FROM kassa_shifts WHERE cashier_id=@u AND status='open'", "@u", s.CashierId) > 0)
                        throw new ValidationException("Смена уже открыта.");
                    if (Sql.Scalar(c, "SELECT COUNT(*) FROM kassa_shifts WHERE status='open'") > 0)
                        throw new ValidationException("На кассе уже открыта смена другого сотрудника. Сначала её нужно закрыть.");
                    using (var cmd = Sql.Cmd(c, "INSERT INTO kassa_shifts(uid,cashier_id,opening_amount_minor,opened_at,status) VALUES(@uid,@u,@o,@t,'open')",
                        "@uid", s.Uid, "@u", s.CashierId, "@o", s.OpeningAmount.Minor, "@t", Db.Iso(s.OpenedAt))) cmd.ExecuteNonQuery();
                    var id = Sql.LastId(c);
                    AuditWriter.Write(c, audit, id);
                    var cashierUid = OutboxWriter.Uid(c, "users", s.CashierId);
                    OutboxWriter.Enqueue(c, SyncEventTypes.ShiftOpened, s.Uid, OutboxWriter.Uid(c, "users", audit?.UserId) ?? cashierUid, s.OpenedAt, new JObject
                    {
                        ["shift_uid"] = s.Uid,
                        ["cashier_uid"] = cashierUid,
                        ["opening_amount"] = s.OpeningAmount.Minor,
                        ["opened_at"] = Db.Iso(s.OpenedAt),
                        ["opened_via"] = "local"
                    });
                    tx.Commit();
                    return id;
                }
                catch { tx.Rollback(); s.Uid = null; throw; }
            }
        }

        public void Close(Shift s, AuditRecord audit = null)
        {
            using (var c = _db.Open())
            using (var tx = c.BeginTransaction())
            {
                try
                {
                    // Ожидаемая сумма пересчитывается внутри транзакции: если после показа/расчёта прошла операция по смене,
                    // закрывать по устаревшей сумме нельзя.
                    var expectedNow = ExpectedMinor(c, s.Id);
                    if (expectedNow == null) throw new ValidationException("Смена уже закрыта.");
                    if (expectedNow.Value != s.ExpectedClosingAmount.Value.Minor)
                        throw new ValidationException("По смене прошла новая операция. Пересчитайте наличные и закройте смену ещё раз.");
                    using (var cmd = Sql.Cmd(c, "UPDATE kassa_shifts SET expected_closing_amount_minor=@e,actual_closing_amount_minor=@a,difference_minor=@d,closed_at=@t,status='closed' WHERE id=@id AND status='open'",
                        "@e", s.ExpectedClosingAmount.Value.Minor, "@a", s.ActualClosingAmount.Value.Minor, "@d", s.Difference.Value.Minor, "@t", Db.Iso(s.ClosedAt.Value), "@id", s.Id))
                    {
                        if (cmd.ExecuteNonQuery() != 1) throw new ValidationException("Смена уже закрыта.");
                    }
                    AuditWriter.Write(c, audit, s.Id);
                    var shiftUid = OutboxWriter.Uid(c, "kassa_shifts", s.Id);
                    var closedByUid = OutboxWriter.Uid(c, "users", audit?.UserId);
                    OutboxWriter.Enqueue(c, SyncEventTypes.ShiftClosed, shiftUid, closedByUid, s.ClosedAt.Value, new JObject
                    {
                        ["shift_uid"] = shiftUid,
                        ["cashier_uid"] = OutboxWriter.Uid(c, "users", s.CashierId),
                        ["expected_amount"] = s.ExpectedClosingAmount.Value.Minor,
                        ["actual_amount"] = s.ActualClosingAmount.Value.Minor,
                        ["difference"] = s.Difference.Value.Minor,
                        ["close_mode"] = "counted_local",
                        ["closed_by_uid"] = closedByUid,
                        ["closed_at"] = Db.Iso(s.ClosedAt.Value)
                    });
                    tx.Commit();
                }
                catch { tx.Rollback(); throw; }
            }
        }

        public long AddMovement(CashMovement m, AuditRecord audit = null)
        {
            if (string.IsNullOrEmpty(m.Uid)) m.Uid = Identity.NewUid();
            using (var c = _db.Open())
            using (var tx = c.BeginTransaction())
            {
                try
                {
                    var expected = ExpectedMinor(c, m.ShiftId) ?? throw new ValidationException("Смена закрыта. Откройте смену.");
                    if (m.Type == CashMovementType.CashOut && expected < m.Amount.Minor)
                        throw new ValidationException("В кассе недостаточно наличных для изъятия этой суммы.");
                    using (var cmd = Sql.Cmd(c, "INSERT INTO kassa_movements(uid,shift_id,user_id,type,amount_minor,reason,created_at) VALUES(@uid,@s,@u,@t,@a,@r,@c)",
                        "@uid", m.Uid, "@s", m.ShiftId, "@u", m.UserId, "@t", m.Type == CashMovementType.CashIn ? "kassa_in" : "kassa_out",
                        "@a", m.Amount.Minor, "@r", m.Reason, "@c", Db.Iso(m.CreatedAt))) cmd.ExecuteNonQuery();
                    var id = Sql.LastId(c);
                    AuditWriter.Write(c, audit);
                    var userUid = OutboxWriter.Uid(c, "users", m.UserId);
                    OutboxWriter.Enqueue(c, SyncEventTypes.CashMovementRecorded, m.Uid, userUid, m.CreatedAt, new JObject
                    {
                        ["movement_uid"] = m.Uid,
                        ["shift_uid"] = OutboxWriter.Uid(c, "kassa_shifts", m.ShiftId),
                        ["user_uid"] = userUid,
                        ["direction"] = m.Type == CashMovementType.CashIn ? "in" : "out",
                        ["amount"] = m.Amount.Minor,
                        ["reason"] = m.Reason
                    });
                    tx.Commit();
                    return id;
                }
                catch { tx.Rollback(); m.Uid = null; throw; }
            }
        }

        /// <summary>
        /// Ожидаемые наличные открытой смены в этом соединении (та же формула, что ShiftService.Expected);
        /// null — смена не найдена или закрыта.
        /// </summary>
        internal static long? ExpectedMinor(SQLiteConnection c, long shiftId)
        {
            using (var cmd = Sql.Cmd(c, @"SELECT sh.opening_amount_minor
                    + COALESCE((SELECT SUM(total_minor) FROM sales WHERE shift_id=sh.id AND payment_method='cash' AND status='completed'),0)
                    + COALESCE((SELECT SUM(amount_minor) FROM kassa_movements WHERE shift_id=sh.id AND type='kassa_in'),0)
                    - COALESCE((SELECT SUM(amount_minor) FROM kassa_movements WHERE shift_id=sh.id AND type='kassa_out'),0)
                    - COALESCE((SELECT SUM(amount_minor) FROM refunds WHERE shift_id=sh.id AND payment_method='cash'),0)
                  FROM kassa_shifts sh WHERE sh.id=@s AND sh.status='open'", "@s", shiftId))
            {
                var v = cmd.ExecuteScalar();
                return v == null || v is DBNull ? (long?)null : Convert.ToInt64(v);
            }
        }

        public System.Collections.Generic.IList<CashMovement> Movements(long shiftId)
        {
            var list = new System.Collections.Generic.List<CashMovement>();
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, "SELECT id,shift_id,user_id,type,amount_minor,reason,created_at,uid FROM kassa_movements WHERE shift_id=@s ORDER BY created_at,id", "@s", shiftId))
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                    list.Add(new CashMovement
                    {
                        Id = r.GetInt64(0), ShiftId = r.GetInt64(1), UserId = r.GetInt64(2),
                        Type = r.GetString(3) == "kassa_in" ? CashMovementType.CashIn : CashMovementType.CashOut,
                        Amount = new Money(r.GetInt64(4)), Reason = r.GetString(5), CreatedAt = Db.ParseIso(r.GetValue(6)), Uid = Db.Str(r.GetValue(7))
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

        public System.Collections.Generic.IList<Shift> ListAll() => ListWhere("ORDER BY opened_at DESC,id DESC");

        private System.Collections.Generic.IList<Shift> ListWhere(string tail, params object[] kv)
        {
            var list = new System.Collections.Generic.List<Shift>();
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, "SELECT id,cashier_id,opening_amount_minor,expected_closing_amount_minor,actual_closing_amount_minor,difference_minor,opened_at,closed_at,status,uid FROM kassa_shifts " + tail, kv))
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                    list.Add(new Shift
                    {
                        Id = r.GetInt64(0), CashierId = r.GetInt64(1), OpeningAmount = new Money(r.GetInt64(2)),
                        ExpectedClosingAmount = r.IsDBNull(3) ? (Money?)null : new Money(r.GetInt64(3)),
                        ActualClosingAmount = r.IsDBNull(4) ? (Money?)null : new Money(r.GetInt64(4)),
                        Difference = r.IsDBNull(5) ? (Money?)null : new Money(r.GetInt64(5)),
                        OpenedAt = Db.ParseIso(r.GetValue(6)), ClosedAt = r.IsDBNull(7) ? (DateTime?)null : Db.ParseIso(r.GetValue(7)),
                        Status = r.GetString(8) == "open" ? ShiftStatus.Open : ShiftStatus.Closed,
                        Uid = Db.Str(r.GetValue(9))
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
