using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Services;
using Notikikassa.Core.Sync;

namespace Notikikassa.Data
{
    /// <summary>
    /// Сверка после восстановления копии (план 6.7, п. 3): записи, которые CRM уже приняла, восстанавливаются в базе кассы как
    /// совершённые факты — с исходными uid, суммами, временем и номерами продаж. Бизнес-правила продажи повторно не выполняются
    /// (цены каталога не пересчитываются). Существующие записи не перезаписываются. Одна транзакция на страницу; в очередь
    /// кладутся подтверждённые события с теми же event_uid и seq.
    /// </summary>
    public class ReconcileApplier : IReconcileStore
    {
        private class DependencyMissing : Exception { public DependencyMissing(string m) : base(m) { } }

        private readonly Db _db;
        public ReconcileApplier(Db db) { _db = db; }

        public IList<long> ApplyPage(IList<ReconcileEvent> events, IList<long[]> gaps)
        {
            var skipped = new List<long>(); var restored = 0;
            var now = Db.Iso(DateTime.UtcNow);
            using (var c = _db.Open())
            using (var tx = c.BeginTransaction())
            {
                try
                {
                    foreach (var e in events.OrderBy(x => x.Seq))
                    {
                        // Применяются только записи, которые CRM приняла (или ждёт зависимость); дубли и отклонённые — нет.
                        if (e.Status != "accepted" && e.Status != "pending_dependency") continue;
                        var sameSeq = Sql.Text(c, "SELECT event_uid FROM sync_outbox WHERE seq=@s", "@s", e.Seq);
                        if (sameSeq == e.EventUid) continue;            // уже восстановлено при прежней попытке
                        if (sameSeq.Length > 0)
                            throw new ValidationException($"Номер события {e.Seq} занят на кассе другим событием (база могла быть подменена). Сверка остановлена — обратитесь к владельцу.");
                        if (Sql.Scalar(c, "SELECT COUNT(*) FROM sync_outbox WHERE event_uid=@u", "@u", e.EventUid) > 0)
                            throw new ValidationException($"Событие {e.EventUid} уже есть на кассе под другим номером. Сверка остановлена.");
                        var p = Parse(e.PayloadJson);
                        try
                        {
                            Restore(c, e.Type, p, Db.Iso(e.OccurredAt));
                        }
                        catch (DependencyMissing dm)
                        {
                            // Зависит от записи из пропуска (например, возврат по продаже из потерянного события) — пропускается.
                            if (gaps.Any(g => g[0] < e.Seq)) { skipped.Add(e.Seq); continue; }
                            throw new ValidationException($"Событие {e.Seq} ({e.Type}) нельзя восстановить: {dm.Message}");
                        }
                        Exec(c, @"INSERT INTO sync_outbox(seq,event_uid,event_type,schema_version,entity_uid,user_uid,occurred_at,payload,payload_sha256,status,acked_at,created_at)
                                  VALUES(@seq,@eu,@t,@v,@ent,@u,@o,@p,@h,'acked',@now,@now)",
                            "@seq", e.Seq, "@eu", e.EventUid, "@t", e.Type, "@v", e.SchemaVersion < 1 ? 1 : e.SchemaVersion, "@ent", e.EntityUid, "@u", e.UserUid,
                            "@o", Db.Iso(e.OccurredAt), "@p", e.PayloadJson, "@h", e.PayloadSha256, "@now", now);
                        restored++;
                    }
                    if (restored > 0 || skipped.Count > 0)
                        Exec(c, "INSERT INTO audit_log(user_id,action,entity_type,entity_id,created_at,details) VALUES(NULL,'restored_from_crm','terminal',NULL,@t,@d)",
                            "@t", now, "@d", new JObject { ["from_seq"] = events.Min(x => x.Seq), ["to_seq"] = events.Max(x => x.Seq), ["skipped"] = new JArray(skipped) }.ToString(Formatting.None));
                    tx.Commit();
                }
                catch { tx.Rollback(); throw; }
            }
            return skipped;
        }

        public void Complete(long maxSeq, IList<long[]> confirmedLost)
        {
            var now = Db.Iso(DateTime.UtcNow);
            using (var c = _db.Open())
            using (var tx = c.BeginTransaction())
            {
                try
                {
                    // Счётчик продвигается только здесь — после проверки, что пропусков без подтверждения нет (6.7, п. 4).
                    Exec(c, "UPDATE app_meta SET value = CAST(MAX(CAST(value AS INTEGER), @m) AS TEXT) WHERE key='outbox_last_seq'", "@m", maxSeq);
                    SetMeta(c, "reconciled_max_seq", maxSeq.ToString(CultureInfo.InvariantCulture));
                    SetMeta(c, "reconcile_required", "0");
                    foreach (var r in confirmedLost)
                        Exec(c, "INSERT INTO audit_log(user_id,action,entity_type,entity_id,created_at,details) VALUES(NULL,'sequence_gap_confirmed','terminal',NULL,@t,@d)",
                            "@t", now, "@d", new JObject { ["from_seq"] = r[0], ["to_seq"] = r[1] }.ToString(Formatting.None));
                    tx.Commit();
                }
                catch { tx.Rollback(); throw; }
            }
        }

        private static void Restore(SQLiteConnection c, string type, JObject p, string occurredAt)
        {
            switch (type)
            {
                case "shift.opened":
                    if (Id(c, "kassa_shifts", S(p, "shift_uid")) != null) return;
                    if (Sql.Scalar(c, "SELECT COUNT(*) FROM kassa_shifts WHERE status='open'") > 0)
                        throw new ValidationException("На кассе открыта другая смена, а по данным CRM открыта новая. Сверка остановлена.");
                    Exec(c, "INSERT INTO kassa_shifts(uid,cashier_id,opening_amount_minor,opened_at,status,opened_via,opened_command_uid) VALUES(@u,@c,@o,@t,'open',@v,@cmd)",
                        "@u", S(p, "shift_uid"), "@c", Need(c, "users", S(p, "cashier_uid"), "кассир"), "@o", L(p, "opening_amount"), "@t", S(p, "opened_at"),
                        "@v", S(p, "opened_via") == "remote" ? "remote" : "local", "@cmd", S(p, "command_uid"));
                    return;

                case "shift.closed":
                    {
                        var shift = Need(c, "kassa_shifts", S(p, "shift_uid"), "смена");
                        if (Sql.Text(c, "SELECT status FROM kassa_shifts WHERE id=@id", "@id", shift) == "closed") return;
                        Exec(c, @"UPDATE kassa_shifts SET expected_closing_amount_minor=@e, actual_closing_amount_minor=@a, difference_minor=@d, closed_at=@t, status='closed',
                                  close_mode=@m, closed_by_user_id=@by, close_reason=@r, closed_command_uid=@cmd WHERE id=@id",
                            "@e", L(p, "expected_amount"), "@a", LN(p, "actual_amount"), "@d", LN(p, "difference"), "@t", S(p, "closed_at"), "@m", S(p, "close_mode") ?? "counted_local",
                            "@by", Id(c, "users", S(p, "closed_by_uid")), "@r", S(p, "reason"), "@cmd", S(p, "command_uid"), "@id", shift);
                        return;
                    }

                case "cash_movement.recorded":
                    if (Id(c, "kassa_movements", S(p, "movement_uid")) != null) return;
                    Exec(c, "INSERT INTO kassa_movements(uid,shift_id,user_id,type,amount_minor,reason,created_at) VALUES(@u,@s,@us,@t,@a,@r,@c)",
                        "@u", S(p, "movement_uid"), "@s", Need(c, "kassa_shifts", S(p, "shift_uid"), "смена"), "@us", Need(c, "users", S(p, "user_uid"), "сотрудник"),
                        "@t", S(p, "direction") == "in" ? "kassa_in" : "kassa_out", "@a", L(p, "amount"), "@r", S(p, "reason"), "@c", occurredAt);
                    return;

                case "sale.completed":
                    {
                        var saleUid = S(p, "sale_uid");
                        if (Id(c, "sales", saleUid) != null) return;
                        var number = S(p, "sale_number");
                        if (Sql.Scalar(c, "SELECT COUNT(*) FROM sales WHERE sale_number=@n", "@n", number) > 0)
                            throw new ValidationException($"Номер продажи {number} уже занят на кассе другой продажей. Сверка остановлена.");
                        Exec(c, @"INSERT INTO sales(uid,sale_number,cashier_id,shift_id,subtotal_minor,total_minor,payment_method,status,created_at,completed_at,discount_percent_bp,discount_minor)
                                  VALUES(@u,@n,@c,@s,@st,@t,@pm,'completed',@at,@at,@bp,@d)",
                            "@u", saleUid, "@n", number, "@c", Need(c, "users", S(p, "cashier_uid"), "кассир"), "@s", Need(c, "kassa_shifts", S(p, "shift_uid"), "смена"),
                            "@st", L(p, "subtotal"), "@t", L(p, "total"), "@pm", S(p, "payment_method"), "@at", S(p, "completed_at"), "@bp", L(p, "discount_bp"), "@d", L(p, "discount"));
                        var saleId = Sql.LastId(c);
                        foreach (var i in (JArray)p["items"])
                        {
                            var item = (JObject)i;
                            Exec(c, @"INSERT INTO sale_items(uid,sale_id,catalog_item_id,item_name_snapshot,item_type_snapshot,sku_snapshot,quantity,unit_price_minor,unit_cost_minor,line_total_minor,
                                                                  instance_uid,inventory_code,serial_number,assignment_uid,assignment_generation,capability_proof)
                                      VALUES(@u,@s,@ci,@n,@ty,@sku,@q,@p,@co,@lt,@instance,@code,@serial,@assignment,@generation,@proof)",
                                "@u", S(item, "item_uid"), "@s", saleId, "@ci", CatalogItem(c, item), "@n", S(item, "name"), "@ty", S(item, "type") == "service" ? "service" : "product",
                                "@sku", S(item, "sku"), "@q", L(item, "quantity"), "@p", L(item, "unit_price"), "@co", LN(item, "unit_cost"), "@lt", L(item, "line_total"),
                                "@instance", S(item, "instance_uid"), "@code", S(item, "inventory_code"), "@serial", S(item, "serial_number"),
                                "@assignment", S(item, "assignment_uid"), "@generation", LN(item, "assignment_generation"), "@proof", S(item, "capability_proof"));
                        }
                        return;
                    }

                case "refund.created":
                    {
                        var refundUid = S(p, "refund_uid");
                        // A v2/v3 refund with restock=true means that the physical item was
                        // received together with the money refund.  Older restore code only
                        // recreated refund_items, so repair that fact even when the refund row
                        // is already present (the operation is still idempotent).
                        if (Id(c, "refunds", refundUid) != null)
                        {
                            EnsureRestockedPhysicalReturns(c, refundUid, occurredAt);
                            return;
                        }
                        var shiftUid = S(p, "shift_uid");
                        var userId = Need(c, "users", S(p, "user_uid"), "сотрудник");
                        Exec(c, "INSERT INTO refunds(uid,original_sale_id,user_id,shift_id,reason,amount_minor,payment_method,created_at) VALUES(@u,@sale,@us,@s,@r,@a,@pm,@c)",
                            "@u", refundUid, "@sale", Need(c, "sales", S(p, "original_sale_uid"), "продажа"), "@us", userId,
                            "@s", shiftUid == null ? null : (object)Need(c, "kassa_shifts", shiftUid, "смена"), "@r", S(p, "reason"), "@a", L(p, "amount"),
                            "@pm", S(p, "payment_method"), "@c", occurredAt);
                        var refundId = Sql.LastId(c);
                        foreach (var i in (JArray)p["items"])
                        {
                            var item = (JObject)i;
                            Exec(c, "INSERT INTO refund_items(uid,refund_id,sale_item_id,quantity,amount_minor,restock) VALUES(@u,@r,@si,@q,@a,@rs)",
                                "@u", S(item, "item_uid"), "@r", refundId, "@si", Need(c, "sale_items", S(item, "sale_item_uid"), "строка продажи"), "@q", L(item, "quantity"), "@a", L(item, "amount"), "@rs", item["restock"] != null && item["restock"].Type == JTokenType.Boolean && (bool)item["restock"] ? 1 : 0);
                        }
                        EnsureRestockedPhysicalReturns(c, refundUid, occurredAt);
                        return;
                    }

                case "refund.physical_received":
                    if (Id(c, "physical_returns", S(p, "return_uid")) != null) return;
                    var refundItem = Need(c, "refund_items", S(p, "refund_item_uid"), "строка возврата");
                    Exec(c, "INSERT INTO physical_returns(uid,refund_item_id,user_id,reason,received_at) VALUES(@u,@ri,@by,@r,@at)",
                        "@u", S(p, "return_uid"), "@ri", refundItem, "@by", Need(c, "users", S(p, "user_uid"), "сотрудник"), "@r", S(p, "reason"), "@at", S(p, "received_at") ?? occurredAt);
                    return;

                case "shift.close_requested":
                    if (Id(c, "shift_close_requests", S(p, "request_uid")) != null) return;
                    Exec(c, "INSERT INTO shift_close_requests(uid,shift_id,requested_at,requested_via,command_uid) VALUES(@u,@s,@t,@v,@c)",
                        "@u", S(p, "request_uid"), "@s", Need(c, "kassa_shifts", S(p, "shift_uid"), "смена"), "@t", S(p, "requested_at"),
                        "@v", S(p, "requested_via") == "remote" ? "remote" : "local", "@c", S(p, "command_uid"));
                    return;

                case "shift.close_request_cancelled":
                    {
                        var id = Need(c, "shift_close_requests", S(p, "request_uid"), "запрос закрытия");
                        Exec(c, "UPDATE shift_close_requests SET cancelled_at=COALESCE(cancelled_at, @t) WHERE id=@id", "@t", S(p, "cancelled_at"), "@id", id);
                        return;
                    }

                case "shift.count_recorded":
                    if (Id(c, "shift_counts", S(p, "count_uid")) != null) return;
                    Exec(c, "INSERT INTO shift_counts(uid,shift_id,actual_amount_minor,difference_minor,counted_by_user_id,counted_at) VALUES(@u,@s,@a,@d,@by,@t)",
                        "@u", S(p, "count_uid"), "@s", Need(c, "kassa_shifts", S(p, "shift_uid"), "смена"), "@a", L(p, "actual_amount"), "@d", L(p, "difference"),
                        "@by", Need(c, "users", S(p, "counted_by_uid"), "сотрудник"), "@t", S(p, "counted_at"));
                    return;

                default:
                    throw new ValidationException("Неизвестный тип события для сверки: " + type);
            }
        }

        /// <summary>
        /// Позиция каталога для строки продажи. Если её нет на кассе (создана после копии и не попала в CRM-каталог), заводится
        /// отключённая позиция с тем же uid по снимку строки — история продаж сохраняется, продавать её нельзя.
        /// </summary>
        private static long CatalogItem(SQLiteConnection c, JObject item)
        {
            var uid = S(item, "catalog_item_uid");
            var id = Id(c, "catalog_items", uid);
            if (id != null) return id.Value;
            var category = Id(c, "categories", "00000000000000000000000000000001");
            if (category == null)
            {
                Exec(c, "INSERT INTO categories(uid,name,sort_order,is_active,created_at) VALUES('00000000000000000000000000000001', 'Восстановлено из CRM', 9999, 0, @t)", "@t", Db.Iso(DateTime.UtcNow));
                category = Sql.LastId(c);
            }
            var now = Db.Iso(DateTime.UtcNow);
            Exec(c, @"INSERT INTO catalog_items(uid,type,category_id,name,sku,sale_price_minor,is_active,created_at,updated_at) VALUES(@u,@t,@cat,@n,@sku,@p,0,@now,@now)",
                "@u", uid, "@t", S(item, "type") == "service" ? "service" : "product", "@cat", category.Value, "@n", S(item, "name"), "@sku", S(item, "sku"),
                "@p", Math.Max(1L, L(item, "unit_price")), "@now", now);
            return Sql.LastId(c);
        }

        private static JObject Parse(string json)
        {
            using (var reader = new JsonTextReader(new System.IO.StringReader(json ?? "")) { DateParseHandling = DateParseHandling.None })
                return JObject.Load(reader);
        }

        private static string S(JObject p, string key) { var t = p[key]; return t == null || t.Type == JTokenType.Null ? null : (string)t; }

        private static void EnsureRestockedPhysicalReturns(SQLiteConnection c, string refundUid, string occurredAt)
        {
            var pending = new List<Tuple<long, long, string>>();
            using (var cmd = Sql.Cmd(c, @"SELECT ri.id, r.user_id, r.reason
                                          FROM refund_items ri
                                          JOIN refunds r ON r.id = ri.refund_id
                                          WHERE r.uid=@u AND ri.restock=1
                                            AND NOT EXISTS (SELECT 1 FROM physical_returns pr WHERE pr.refund_item_id=ri.id)", "@u", refundUid))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                    pending.Add(Tuple.Create(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2)));
            }

            foreach (var item in pending)
                Exec(c, "INSERT INTO physical_returns(uid,refund_item_id,user_id,reason,received_at) VALUES(@u,@ri,@by,@r,@at)",
                    "@u", Identity.NewUid(), "@ri", item.Item1, "@by", item.Item2, "@r", item.Item3, "@at", occurredAt);
        }

        private static long L(JObject p, string key)
        {
            var t = p[key];
            if (t == null || t.Type != JTokenType.Integer) throw new ValidationException("В событии CRM нет целого значения поля " + key + ".");
            return (long)t;
        }

        private static object LN(JObject p, string key)
        {
            var t = p[key];
            if (t == null || t.Type == JTokenType.Null) return null;
            if (t.Type != JTokenType.Integer) throw new ValidationException("В событии CRM поле " + key + " — не целое число.");
            return (long)t;
        }

        private static long? Id(SQLiteConnection c, string table, string uid)
        {
            if (string.IsNullOrEmpty(uid)) return null;
            using (var cmd = Sql.Cmd(c, "SELECT id FROM " + table + " WHERE uid=@u", "@u", uid))
            {
                var v = cmd.ExecuteScalar();
                return v == null || v is DBNull ? (long?)null : Convert.ToInt64(v);
            }
        }

        private static long Need(SQLiteConnection c, string table, string uid, string what) =>
            Id(c, table, uid) ?? throw new DependencyMissing($"на кассе нет записи «{what}» ({uid}).");

        private static void SetMeta(SQLiteConnection c, string key, string value) =>
            Exec(c, "INSERT INTO app_meta(key,value) VALUES(@k,@v) ON CONFLICT(key) DO UPDATE SET value=excluded.value", "@k", key, "@v", value);

        private static void Exec(SQLiteConnection c, string sql, params object[] kv)
        {
            using (var cmd = Sql.Cmd(c, sql, kv)) cmd.ExecuteNonQuery();
        }
    }
}
