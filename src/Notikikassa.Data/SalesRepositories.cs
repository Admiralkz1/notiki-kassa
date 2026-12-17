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

        public void CreateCompleted(Sale sale, AuditRecord audit = null)
        {
            using (var c = _db.Open())
            using (var tx = c.BeginTransaction())
            {
                try
                {
                    KassaGuard.Check(c, KassaOperation.Sale, audit, sale.ShiftId);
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
                        using (var cmd = Sql.Cmd(c, @"INSERT INTO sale_items(uid,sale_id,catalog_item_id,item_name_snapshot,item_type_snapshot,sku_snapshot,quantity,unit_price_minor,unit_cost_minor,line_total_minor,
                                instance_uid,inventory_code,serial_number,assignment_uid,assignment_generation,capability_proof)
                                VALUES(@uid,@s,@ci,@n,@ty,@sku,@q,@p,@co,@lt,@instance,@code,@serial,@assignment,@generation,@proof)",
                            "@uid", i.Uid, "@s", sale.Id, "@ci", i.CatalogItemId, "@n", i.ItemNameSnapshot, "@ty", i.ItemTypeSnapshot == ItemType.Service ? "service" : "product",
                            "@sku", i.SkuSnapshot, "@q", i.Quantity, "@p", i.UnitPrice.Minor, "@co", i.UnitCost.HasValue ? (object)i.UnitCost.Value.Minor : null,
                            "@lt", i.LineTotal.Minor, "@instance", i.InstanceUid, "@code", i.InventoryCode, "@serial", i.SerialNumber,
                            "@assignment", i.AssignmentUid, "@generation", i.AssignmentGeneration, "@proof", i.CapabilityProof))
                            cmd.ExecuteNonQuery();

                        if (i.AssignmentUid != null)
                        {
                            using (var consume = Sql.Cmd(c, @"UPDATE serialized_assignments
                                    SET status='consumed', consumed_sale_uid=@sale, updated_at=@now
                                    WHERE assignment_uid=@assignment AND generation=@generation AND status='active'",
                                "@sale", sale.Uid, "@now", Db.Iso(DateTime.UtcNow), "@assignment", i.AssignmentUid, "@generation", i.AssignmentGeneration.Value))
                            {
                                if (consume.ExecuteNonQuery() != 1)
                                    throw new ValidationException("Серийный экземпляр уже использован или назначение отозвано. Чек не сохранён.");
                            }
                        }
                        i.Id = Sql.LastId(c);
                        i.SaleId = sale.Id;
                    }
                    AuditWriter.Write(c, audit, sale.Id); // в той же транзакции: нет аудита — нет и продажи
                    SyncEventBuilder.Sale(c, sale.Id);  // и события для CRM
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

        public Shift GetById(long shiftId) => System.Linq.Enumerable.FirstOrDefault(ListWhere("WHERE id=@id", "@id", shiftId));

        public Shift GetOpenForUser(long userId) => System.Linq.Enumerable.FirstOrDefault(ListWhere("WHERE cashier_id=@u AND status='open'", "@u", userId));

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
                    KassaGuard.Check(c, KassaOperation.OpenShift, audit);
                    // Одна касса — одна открытая смена (решение Р5): проверяется внутри транзакции; триггер страхует запись в обход программы.
                    if (Sql.Scalar(c, "SELECT COUNT(*) FROM kassa_shifts WHERE cashier_id=@u AND status='open'", "@u", s.CashierId) > 0)
                        throw new ValidationException("Смена уже открыта.");
                    if (Sql.Scalar(c, "SELECT COUNT(*) FROM kassa_shifts WHERE status='open'") > 0)
                        throw new ValidationException("На кассе уже открыта смена другого сотрудника. Сначала её нужно закрыть.");
                    using (var cmd = Sql.Cmd(c, "INSERT INTO kassa_shifts(uid,cashier_id,opening_amount_minor,opened_at,status,opened_via,opened_command_uid) VALUES(@uid,@u,@o,@t,'open',@via,@cmd)",
                        "@uid", s.Uid, "@u", s.CashierId, "@o", s.OpeningAmount.Minor, "@t", Db.Iso(s.OpenedAt),
                        "@via", s.OpenedVia == "remote" ? "remote" : "local", "@cmd", s.OpenedCommandUid)) cmd.ExecuteNonQuery();
                    var id = Sql.LastId(c);
                    AuditWriter.Write(c, audit, id);
                    SyncEventBuilder.ShiftOpened(c, id, audit?.UserId);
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
                    KassaGuard.Check(c, KassaOperation.CloseShift, audit);
                    // Ожидаемая сумма пересчитывается внутри транзакции: если после показа/расчёта прошла операция по смене,
                    // закрывать по устаревшей сумме нельзя.
                    var expectedNow = ExpectedMinor(c, s.Id);
                    if (expectedNow == null) throw new ValidationException("Смена уже закрыта.");
                    if (expectedNow.Value != s.ExpectedClosingAmount.Value.Minor)
                        throw new ValidationException("По смене прошла новая операция. Пересчитайте наличные и закройте смену ещё раз.");
                    // Закрытие без пересчёта: фактическая сумма и расхождение остаются пустыми (Р16).
                    var mode = s.CloseMode ?? "counted_local";
                    if ((mode == "forced_unverified") != (s.ActualClosingAmount == null))
                        throw new ValidationException("Закрытие без пересчёта — без фактической суммы; остальные — только с ней.");
                    using (var cmd = Sql.Cmd(c, @"UPDATE kassa_shifts SET expected_closing_amount_minor=@e,actual_closing_amount_minor=@a,difference_minor=@d,closed_at=@t,status='closed',
                                                 close_mode=@m,closed_by_user_id=@by,close_reason=@r,closed_command_uid=@cmd WHERE id=@id AND status='open'",
                        "@e", s.ExpectedClosingAmount.Value.Minor, "@a", s.ActualClosingAmount.HasValue ? (object)s.ActualClosingAmount.Value.Minor : null,
                        "@d", s.Difference.HasValue ? (object)s.Difference.Value.Minor : null, "@t", Db.Iso(s.ClosedAt.Value), "@m", mode,
                        "@by", s.ClosedByUserId, "@r", s.CloseReason, "@cmd", s.ClosedCommandUid, "@id", s.Id))
                    {
                        if (cmd.ExecuteNonQuery() != 1) throw new ValidationException("Смена уже закрыта.");
                    }
                    AuditWriter.Write(c, audit, s.Id);
                    SyncEventBuilder.ShiftClosed(c, s.Id, audit?.UserId);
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
                    KassaGuard.Check(c, m.Type == CashMovementType.CashIn ? KassaOperation.CashIn : KassaOperation.CashOut, audit, m.ShiftId);
                    var expected = ExpectedMinor(c, m.ShiftId) ?? throw new ValidationException("Смена закрыта. Откройте смену.");
                    if (m.Type == CashMovementType.CashOut && expected < m.Amount.Minor)
                        throw new ValidationException("В кассе недостаточно наличных для изъятия этой суммы.");
                    using (var cmd = Sql.Cmd(c, "INSERT INTO kassa_movements(uid,shift_id,user_id,type,amount_minor,reason,created_at) VALUES(@uid,@s,@u,@t,@a,@r,@c)",
                        "@uid", m.Uid, "@s", m.ShiftId, "@u", m.UserId, "@t", m.Type == CashMovementType.CashIn ? "kassa_in" : "kassa_out",
                        "@a", m.Amount.Minor, "@r", m.Reason, "@c", Db.Iso(m.CreatedAt))) cmd.ExecuteNonQuery();
                    var id = Sql.LastId(c);
                    AuditWriter.Write(c, audit);
                    SyncEventBuilder.CashMovement(c, id);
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
            using (var cmd = Sql.Cmd(c, @"SELECT id,cashier_id,opening_amount_minor,expected_closing_amount_minor,actual_closing_amount_minor,difference_minor,opened_at,closed_at,status,uid,
                    opened_via,opened_command_uid,close_mode,closed_by_user_id,close_reason,closed_command_uid,
                    EXISTS (SELECT 1 FROM shift_close_requests q WHERE q.shift_id = kassa_shifts.id AND q.cancelled_at IS NULL) AS close_requested
                  FROM kassa_shifts " + tail, kv))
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
                        Uid = Db.Str(r.GetValue(9)),
                        OpenedVia = Db.Str(r.GetValue(10)) ?? "local", OpenedCommandUid = Db.Str(r.GetValue(11)),
                        CloseMode = r.GetString(8) == "closed" ? (Db.Str(r.GetValue(12)) ?? "counted_local") : null,
                        ClosedByUserId = r.IsDBNull(13) ? (long?)null : r.GetInt64(13), CloseReason = Db.Str(r.GetValue(14)), ClosedCommandUid = Db.Str(r.GetValue(15)),
                        CloseRequested = r.GetString(8) == "open" && Convert.ToInt64(r.GetValue(16)) == 1
                    });
            return list;
        }

        public Shift GetByUid(string uid) => System.Linq.Enumerable.FirstOrDefault(ListWhere("WHERE uid=@u", "@u", uid ?? ""));

        public bool HasActiveCloseRequest(long shiftId)
        {
            using (var c = _db.Open()) return KassaGuard.CloseRequested(c, shiftId);
        }

        public void RequestClose(long shiftId, string requestUid, string via, string commandUid, string initiatorJson, DateTime at, AuditRecord audit)
        {
            using (var c = _db.Open())
            using (var tx = c.BeginTransaction()) // BEGIN IMMEDIATE: операция, начатая раньше, завершится; после запроса — отказ (7.4)
            {
                try
                {
                    KassaGuard.Check(c, KassaOperation.CloseShift, audit);
                    if (Sql.Scalar(c, "SELECT COUNT(*) FROM kassa_shifts WHERE id=@s AND status='open'", "@s", shiftId) != 1)
                        throw new CommandRejectedException("state_changed", "Смена не найдена или уже закрыта.");
                    if (KassaGuard.CloseRequested(c, shiftId)) { tx.Rollback(); return; }
                    using (var cmd = Sql.Cmd(c, "INSERT INTO shift_close_requests(uid,shift_id,requested_at,requested_via,command_uid,initiator) VALUES(@u,@s,@t,@v,@c,@i)",
                        "@u", requestUid, "@s", shiftId, "@t", Db.Iso(at), "@v", via == "remote" ? "remote" : "local", "@c", commandUid, "@i", initiatorJson)) cmd.ExecuteNonQuery();
                    var id = Sql.LastId(c);
                    AuditWriter.Write(c, audit, shiftId);
                    SyncEventBuilder.CloseRequested(c, id);
                    tx.Commit();
                }
                catch { tx.Rollback(); throw; }
            }
        }

        public bool CancelCloseRequest(long shiftId, string commandUid, DateTime at, AuditRecord audit)
        {
            using (var c = _db.Open())
            using (var tx = c.BeginTransaction())
            {
                try
                {
                    var id = Sql.Scalar(c, @"SELECT COALESCE((SELECT q.id FROM shift_close_requests q JOIN kassa_shifts s ON s.id = q.shift_id
                                              WHERE q.shift_id=@s AND q.cancelled_at IS NULL AND s.status='open'), 0)", "@s", shiftId);
                    if (id == 0) { tx.Rollback(); return false; }
                    using (var cmd = Sql.Cmd(c, "UPDATE shift_close_requests SET cancelled_at=@t WHERE id=@id", "@t", Db.Iso(at), "@id", id)) cmd.ExecuteNonQuery();
                    AuditWriter.Write(c, audit, shiftId);
                    SyncEventBuilder.CloseRequestCancelled(c, id, commandUid);
                    tx.Commit();
                    return true;
                }
                catch { tx.Rollback(); throw; }
            }
        }

        public long RecordCount(ShiftCount n, AuditRecord audit)
        {
            using (var c = _db.Open())
            using (var tx = c.BeginTransaction())
            {
                try
                {
                    var expected = Sql.Text(c, "SELECT CAST(expected_closing_amount_minor AS TEXT) FROM kassa_shifts WHERE id=@s AND status='closed' AND close_mode='forced_unverified'", "@s", n.ShiftId);
                    if (expected.Length == 0) throw new ValidationException("Пересчёт вносится только для смены, закрытой без пересчёта.");
                    if (n.Difference.Minor != n.ActualAmount.Minor - long.Parse(expected, CultureInfo.InvariantCulture))
                        throw new ValidationException("Расхождение не совпадает с ожидаемой суммой закрытия.");
                    using (var cmd = Sql.Cmd(c, "INSERT INTO shift_counts(uid,shift_id,actual_amount_minor,difference_minor,counted_by_user_id,counted_at) VALUES(@u,@s,@a,@d,@by,@t)",
                        "@u", n.Uid, "@s", n.ShiftId, "@a", n.ActualAmount.Minor, "@d", n.Difference.Minor, "@by", n.CountedByUserId, "@t", Db.Iso(n.CountedAt))) cmd.ExecuteNonQuery();
                    var id = Sql.LastId(c);
                    AuditWriter.Write(c, audit, n.ShiftId);
                    SyncEventBuilder.CountRecorded(c, id);
                    tx.Commit();
                    return id;
                }
                catch { tx.Rollback(); throw; }
            }
        }

        public System.Collections.Generic.IList<PaymentTotals> PaymentBreakdown(long shiftId)
        {
            var totals = new System.Collections.Generic.List<PaymentTotals>();
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, @"SELECT payment_method, SUM(paid), SUM(returned) FROM (
                SELECT payment_method, total_minor AS paid, 0 AS returned FROM sales WHERE shift_id=@s AND status='completed'
                UNION ALL
                SELECT payment_method, 0, amount_minor FROM refunds WHERE shift_id=@s
            ) GROUP BY payment_method", "@s", shiftId))
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                    totals.Add(new PaymentTotals { Method = SaleRepository.ParseMethod(r.GetString(0)),
                        Sales = new Money(r.GetInt64(1)), Refunds = new Money(r.GetInt64(2)) });
            return totals;
        }

        public Money CashSalesTotal(long shiftId)
        {
            using (var c = _db.Open())
                return new Money(Sql.Scalar(c, "SELECT COALESCE(SUM(total_minor),0) FROM sales WHERE shift_id=@s AND payment_method='cash' AND status='completed'", "@s", shiftId));
        }
    }
}
