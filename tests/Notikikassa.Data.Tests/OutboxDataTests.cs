using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Sync;
using Notikikassa.Core.Services;
using Xunit;

namespace Notikikassa.Data.Tests
{
    /// <summary>
    /// Очередь событий для CRM (план интеграции, разделы 6.1–6.4): событие пишется в той же транзакции,
    /// что операция и аудит; seq монотонен и не переиспользуется; у каждого события свой event_uid.
    /// </summary>
    public class OutboxDataTests
    {
        private class Clock : IClock { public DateTime UtcNow { get; set; } = new DateTime(2026, 11, 23, 9, 0, 0, DateTimeKind.Utc); }

        private class Env : IDisposable
        {
            public TempDb T = new TempDb(); public Clock Clock = new Clock();
            public User Owner, Cashier; public long MouseId;
            public SaleService Sales; public ShiftService Shifts; public RefundService Refunds; public ShiftRepository ShiftRepo;

            public Env()
            {
                new MigrationRunner(T.Db).Migrate();
                var users = new UserRepository(T.Db); var audit = new AuditLogRepository(T.Db, Clock);
                ShiftRepo = new ShiftRepository(T.Db);
                Owner = new AuthService(users, audit, Clock, new LoginThrottle(Clock), 100).CreateOwner("Владелец", "owner", "1234");
                Cashier = new UserService(users, audit, Clock, 100, ShiftRepo).CreateCashier(Owner, "Айдар", "aidar", "5678");
                var catalogRepo = new CatalogRepository(T.Db);
                var cat = new CatalogService(new CategoryRepository(T.Db), catalogRepo, audit, Clock);
                var c = cat.SaveCategory(Owner, new Category { Name = "Мыши" });
                MouseId = cat.Save(Owner, new CatalogItem { Name = "Мышь", Sku = "M185", CategoryId = c.Id, SalePrice = Money.FromTenge(5000), PurchasePrice = Money.FromTenge(3500) }).Id;
                Sales = new SaleService(catalogRepo, new SaleRepository(T.Db), ShiftRepo, audit, Clock);
                Shifts = new ShiftService(ShiftRepo, audit, Clock);
                Refunds = new RefundService(new RefundRepository(T.Db), new SaleQueryRepository(T.Db), ShiftRepo, audit, Clock);
            }

            public Sale Sell(User u, int qty, PaymentMethod m = PaymentMethod.Cash, int discountBp = 0)
            {
                var cart = new Cart(); var i = new CatalogRepository(T.Db).GetById(MouseId); cart.Add(i); cart.SetQuantity(i.Id, qty);
                cart.SetDiscountBasisPoints(discountBp);
                return Sales.Complete(u, cart, m);
            }

            public List<Dictionary<string, object>> Events()
            {
                var list = new List<Dictionary<string, object>>();
                using (var c = T.Db.Open())
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "SELECT seq,event_uid,event_type,schema_version,entity_uid,user_uid,occurred_at,payload,payload_sha256,status FROM sync_outbox ORDER BY seq";
                    using (var r = cmd.ExecuteReader())
                        while (r.Read())
                        {
                            var row = new Dictionary<string, object>();
                            for (var k = 0; k < r.FieldCount; k++) row[r.GetName(k)] = r.IsDBNull(k) ? null : r.GetValue(k);
                            list.Add(row);
                        }
                }
                return list;
            }

            public string Scalar(string sql) { using (var c = T.Db.Open()) using (var cmd = c.CreateCommand()) { cmd.CommandText = sql; var v = cmd.ExecuteScalar(); return v == null || v is DBNull ? null : v.ToString(); } }
            public void Exec(string sql) { using (var c = T.Db.Open()) using (var cmd = c.CreateCommand()) { cmd.CommandText = sql; cmd.ExecuteNonQuery(); } }
            public void Dispose() => T.Dispose();
        }

        [Fact]
        public void Catalog_history_uses_local_sales_and_refunds_without_new_events()
        {
            using (var e = new Env())
            {
                var src = new ImportSource(e.T.Db);
                var empty = JObject.Parse(src.CatalogImportJson("db"))["history"];
                Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", (string)empty["sales"]["sha256"]);
                e.Shifts.Open(e.Cashier, Money.Zero);
                var sale = e.Sell(e.Cashier, 2);
                e.Refunds.Refund(e.Owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = sale.Items[0].Id, Quantity = 1 } }, "брак");
                var before = e.Events().Count;
                var history = JObject.Parse(src.CatalogImportJson("db"))["history"];
                Assert.Equal(before, (int)history["through_seq"]);
                Assert.Equal(1, (int)history["sales"]["count"]);
                Assert.Equal(1, (int)history["refunds"]["count"]);
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    string Hash(string line) => BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(line))).Replace("-", "").ToLowerInvariant();
                    Assert.Equal(Hash(e.Scalar("SELECT uid FROM sales") + ":1000000\n"), (string)history["sales"]["sha256"]);
                    Assert.Equal(Hash(e.Scalar("SELECT uid FROM refunds") + ":500000\n"), (string)history["refunds"]["sha256"]);
                }
                Assert.True(JToken.DeepEquals(history, JObject.Parse(src.CatalogImportJson("db"))["history"]));
                Assert.Equal(before, e.Events().Count);
            }
        }

        private static JObject Payload(Dictionary<string, object> e) => JObject.Parse((string)e["payload"]);

        private sealed class ReceiptServer : IReceiptTransport
        {
            public bool Supported = true;
            public bool Confirmed;
            public bool SupportsReceipts(SyncCredentials c) => Supported;
            public bool AttachReceipt(SyncCredentials c, string eventUid, string entityUid, string hash, string receipt) => true;
            public string ReceiptStatus(SyncCredentials c, string[] uids)
            {
                var rows = new JArray();
                foreach (var uid in uids) rows.Add(new JObject
                {
                    ["receipt_uid"] = uid, ["state"] = Confirmed ? "confirmed" : "pending_dependency", ["assemblies"] = new JArray()
                });
                return new JObject { ["receipts"] = rows }.ToString();
            }
        }

        [Fact]
        public void Receipt_confirmation_survives_outbox_pruning_and_downgrade()
        {
            using var e = new Env();
            var meta = new AppMetaRepository(e.T.Db);
            meta.Set("crm_base_url", "https://example.test");
            meta.Set("terminal_code","A1");
            var creds = new SyncCredentials { BaseUrl = meta.Get("crm_base_url"), TerminalCode = meta.TerminalCode, DatabaseId = meta.DatabaseId };
            var server = new ReceiptServer();
            var exchange = new ReceiptExchange(e.T.Db, server);
            e.Shifts.Open(e.Cashier, Money.Zero);
            Assert.Null(exchange.Sync(creds));
            var first = e.Sell(e.Cashier, 1);
            var row = new OutboxRepository(e.T.Db).TakeDue(e.Clock.UtcNow, 10).Single(x => x.EventType == "sale.completed");
            Assert.True(row.ExtendedReceipt);
            var receipt = JObject.Parse(row.Payload)["receipt"];
            Assert.Equal("ks-" + first.Uid, (string)receipt["receipt_uid"]);
            Assert.Null(receipt["total"]);
            Assert.Equal(OutboxWriter.Sha256Hex(row.Payload), row.PayloadSha256);
            new OutboxRepository(e.T.Db).MarkAcked(row.EventUid, e.Clock.UtcNow);
            e.Exec("DELETE FROM sync_outbox WHERE status='acked'");
            exchange.Sync(creds);
            Assert.Equal("acked", e.Scalar("SELECT state FROM receipt_sync"));
            server.Confirmed = true;
            exchange.Sync(creds);
            Assert.Equal("confirmed", e.Scalar("SELECT state FROM receipt_sync"));
            server.Supported = false;
            Assert.NotNull(exchange.Sync(creds));
            e.Sell(e.Cashier, 1);
            Assert.Null(JObject.Parse(e.Scalar("SELECT payload FROM sync_outbox WHERE event_type='sale.completed'"))["receipt"]);
            Assert.Equal("1", e.Scalar("SELECT count(*) FROM receipt_sync WHERE state='confirmed'"));
        }

        private class TestDevice : ReceiptDevice.IKeys
        {
            public string Prove(string name, bool create) => "test-key";
        }

        [Fact]
        public void Original_claim_precedes_dispatch_and_survives_failure()
        {
            using var e = new Env();
            e.T.Db.DeviceKeys = new TestDevice();
            e.Shifts.Open(e.Cashier, Money.Zero);
            var prior = e.Sell(e.Cashier, 1);
            var receipts = new ReceiptPreview(e.T.Db);
            Assert.Throws<UnauthorizedAccessException>(() => receipts.ActivateFutureOriginals(e.Cashier));
            receipts.ActivateFutureOriginals(e.Owner);
            var installation = Guid.Parse(e.Scalar("SELECT value FROM app_meta WHERE key='receipt_device_v1'").Split(':')[0]);
            Assert.False(receipts.Documents(e.Cashier, prior.Id)[0].CanIssue);
            var sale = e.Sell(e.Cashier, 1);
            var uid = "ks-" + sale.Uid;
            var request = Guid.NewGuid();
            var count = 0;
            Action<string> send = text =>
            {
                count++;
                Assert.Equal("1", e.Scalar("SELECT count(*) FROM receipt_original_claims"));
                throw new IOException();
            };
            Assert.Throws<IOException>(() => receipts.OutputOriginal(e.Cashier, uid, request, installation, 58, send));
            Assert.Equal("failed", receipts.OutputOriginal(e.Cashier, uid, request, installation, 58, send));
            Assert.Throws<SQLiteException>(() => receipts.OutputOriginal(e.Cashier, uid, Guid.NewGuid(), installation, 58, send));
            Assert.False(receipts.Documents(e.Cashier, sale.Id)[0].CanIssue);
            var other = e.Sell(e.Cashier, 1);
            OriginalLedger.BeforeRestore(e.T.Db);
            Assert.Throws<InvalidOperationException>(() => receipts.OutputOriginal(e.Cashier, "ks-" + other.Uid, Guid.NewGuid(), installation, 58, send));
            Assert.Equal(1, count);
        }

        private class AuditServer : IPrintTransport
        {
            public string Last;
            public string Answer;
            public string SendPrintHistory(SyncCredentials credentials, string events)
            {
                Last = events;
                var batch = JArray.Parse(events);
                return new JObject { ["results"] = new JArray(new JObject
                {
                    ["event_uid"] = batch[0]["event_uid"], ["status"] = Answer
                }) }.ToString();
            }
        }

        [Fact]
        public void Print_delivery_resends_same_request_before_result()
        {
            using var e = new Env();
            e.Shifts.Open(e.Cashier, Money.Zero);
            var sale = e.Sell(e.Cashier, 3, PaymentMethod.Cash, 1000);
            new ReceiptPreview(e.T.Db).OutputCopy(e.Cashier, "ks-" + sale.Uid, Guid.NewGuid(), Guid.NewGuid(), 58, true, _ => { });
            var server = new AuditServer { Answer = "pending_dependency" };
            var delivery = new PrintDelivery(e.T.Db, server);
            Assert.NotNull(delivery.Sync(new SyncCredentials()));
            var original = server.Last;
            Assert.Contains("requested", original);
            Assert.DoesNotContain("Мышь", original);
            Assert.Equal("2", e.Scalar("SELECT count(*) FROM receipt_print_outbox"));
            e.Exec("UPDATE receipt_print_outbox SET retry_at=NULL");
            server.Answer = "duplicate";
            Assert.Null(delivery.Sync(new SyncCredentials()));
            Assert.Equal(original, server.Last);
            server.Answer = "accepted";
            Assert.Null(delivery.Sync(new SyncCredentials()));
            Assert.Contains("submitted", server.Last);
            Assert.Equal("0", e.Scalar("SELECT count(*) FROM receipt_print_outbox"));
            Assert.Equal("1", e.Scalar("SELECT count(*) FROM receipt_print_results"));
        }

        [Fact]
        public void Copies_are_idempotent_audited_and_outside_financial_sequence()
        {
            using var e = new Env();
            e.Shifts.Open(e.Cashier, Money.Zero);
            var sale = e.Sell(e.Cashier, 3, PaymentMethod.Cash, 1000);
            var search = new SaleQueryService(new SaleQueryRepository(e.T.Db));
            var filter = new SaleFilter { ReceiptQuery = e.Scalar("SELECT number FROM receipt_documents") };
            Assert.Equal(sale.Id, Assert.Single(search.Search(e.Cashier, filter)).Id);
            Assert.Empty(search.Search(new User { Id = 999, Role = e.Cashier.Role, IsActive = true }, filter));
            var service = new ReceiptPreview(e.T.Db);
            var uid = "ks-" + sale.Uid;
            var request = Guid.NewGuid();
            var install = Guid.NewGuid();
            var before = e.Scalar("SELECT max(seq) FROM sync_outbox");
            int calls = 0;
            Action<string> send = text =>
            {
                calls++;
                Assert.Contains("Мышь", text);
                Assert.Equal("reserved", service.OutputCopy(e.Cashier, uid, request, install, 58, true, _ => calls++));
            };
            Assert.Equal("submitted", service.OutputCopy(e.Cashier, uid, request, install, 58, true, send));
            Assert.Equal("submitted", service.OutputCopy(e.Cashier, uid, request, install, 58, true, send));
            Assert.Throws<InvalidOperationException>(() => service.OutputCopy(e.Cashier, uid, request, install, 80, true, send));
            var failed = Guid.NewGuid();
            Assert.Throws<IOException>(() => service.OutputCopy(e.Owner, uid, failed, install, 80, false, _ => throw new IOException()));
            Assert.Equal("failed", service.OutputCopy(e.Owner, uid, failed, install, 80, false, send));
            Assert.Equal(1, calls);
            Assert.Equal("4", e.Scalar("SELECT count(*) FROM receipt_print_outbox"));
            Assert.Equal("0", e.Scalar("SELECT count(*) FROM receipt_original_claims"));
            Assert.Equal(before, e.Scalar("SELECT max(seq) FROM sync_outbox"));
            Assert.Throws<SQLiteException>(() => e.Exec("DELETE FROM receipt_print_results"));
            Assert.Throws<SQLiteException>(() => e.Exec("UPDATE receipt_print_requests SET width_mm=58"));
        }

        [Fact]
        public void Receipts_survive_catalog_changes_refund_and_outbox_replay()
        {
            using (var e = new Env())
            {
                e.Shifts.Open(e.Cashier, Money.Zero);
                var sale = e.Sell(e.Cashier, 3, PaymentMethod.Cash, 1000);
                const string sql = "SELECT snapshot_json FROM receipt_documents WHERE refund_id IS NULL";
                var original = e.Scalar(sql);
                var doc = JObject.Parse(original);
                Assert.Equal("ks-" + sale.Uid, (string)doc["receipt_uid"]);
                Assert.Equal(1350000L, (long)doc["total"]);
                Assert.Equal(150000L, (long)doc["items"][0]["discount"]);
                Assert.DoesNotContain("unit_cost", original);
                Assert.DoesNotContain(JObject.Parse(original).Descendants().OfType<JValue>(), v => v.Type == JTokenType.Integer && (long)v == 350000L);
                Assert.DoesNotContain("capability_proof", original);
                e.Exec("UPDATE catalog_items SET name='Другое'");
                var refund = e.Refunds.Refund(e.Owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = sale.Items[0].Id, Quantity = 1 } }, "брак");
                var returned = JObject.Parse(e.Scalar("SELECT snapshot_json FROM receipt_documents WHERE refund_id IS NOT NULL"));
                Assert.Equal("kr-" + refund.Uid, (string)returned["receipt_uid"]);
                Assert.Equal("ks-" + sale.Uid, (string)returned["original_receipt_uid"]);
                Assert.Equal("Мышь", (string)returned["items"][0]["name"]);
                Assert.Equal(450000L, (long)returned["total"]);
                e.Exec("DELETE FROM sync_outbox");
                new HistoryBackfill(e.T.Db).Run();
                Assert.Equal("2", e.Scalar("SELECT count(*) FROM receipt_documents"));
                Assert.Equal(original, e.Scalar(sql));
                var preview = new ReceiptPreview(e.T.Db);
                Assert.Equal(2, preview.ForSale(e.Owner, sale.Id).Count);
                Assert.Contains("Мышь", preview.ForSale(e.Cashier, sale.Id)[0]);
                Assert.DoesNotContain(sale.Uid, preview.ForSale(e.Owner, sale.Id)[0]);
                var stranger = new User { Id = 9999, Role = e.Cashier.Role, IsActive = true };
                Assert.Empty(preview.ForSale(stranger, sale.Id));
                Assert.Throws<SQLiteException>(() => e.Exec("UPDATE receipt_documents SET number='changed'"));
                Assert.Throws<SQLiteException>(() => e.Exec("DELETE FROM receipt_documents"));
            }
        }

        [Fact]
        public void Receipt_failure_rolls_back_the_sale_and_its_event()
        {
            using (var e = new Env())
            {
                e.Shifts.Open(e.Cashier, Money.Zero);
                e.Exec("CREATE TRIGGER refuse_receipt BEFORE INSERT ON receipt_documents BEGIN SELECT RAISE(ABORT,'test'); END;");
                Assert.Throws<SQLiteException>(() => e.Sell(e.Cashier, 1));
                Assert.Equal("0", e.Scalar("SELECT count(*) FROM sales"));
                Assert.Equal("0", e.Scalar("SELECT count(*) FROM sale_items"));
                Assert.Single(e.Events());
            }
        }

        [Fact]
        public void Every_financial_operation_writes_exactly_one_pending_event_in_order()
        {
            using (var e = new Env())
            {
                var shift = e.Shifts.Open(e.Cashier, Money.FromTenge(1000));
                var sale = e.Sell(e.Cashier, 3, PaymentMethod.Cash, 1000);
                e.Shifts.CashIn(e.Cashier, Money.FromTenge(500), "размен");
                var refund = e.Refunds.Refund(e.Owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = sale.Items[0].Id, Quantity = 1 } }, "брак");
                e.Shifts.CashOut(e.Owner, Money.FromTenge(200), "инкассация");
                e.Shifts.Close(e.Cashier, Money.FromTenge(10300));

                var ev = e.Events();
                Assert.Equal(new[] { "shift.opened", "sale.completed", "cash_movement.recorded", "refund.created", "cash_movement.recorded", "shift.closed" },
                    ev.Select(x => (string)x["event_type"]).ToArray());
                Assert.Equal(new long[] { 1, 2, 3, 4, 5, 6 }, ev.Select(x => Convert.ToInt64(x["seq"])).ToArray());
                Assert.All(ev, x => Assert.Equal("pending", x["status"]));
                Assert.All(ev, x => Assert.Equal(3L, Convert.ToInt64(x["schema_version"])));
                Assert.Equal(ev.Count, ev.Select(x => x["event_uid"]).Distinct().Count());              // свой event_uid у каждого события
                Assert.All(ev, x => Assert.Equal(OutboxWriter.Sha256Hex((string)x["payload"]), x["payload_sha256"]));
                Assert.Equal("6", e.Scalar("SELECT value FROM app_meta WHERE key='outbox_last_seq'"));

                var shiftUid = e.Scalar($"SELECT uid FROM kassa_shifts WHERE id={shift.Id}");
                var cashierUid = e.Scalar($"SELECT uid FROM users WHERE id={e.Cashier.Id}");
                var ownerUid = e.Scalar($"SELECT uid FROM users WHERE id={e.Owner.Id}");

                var opened = Payload(ev[0]);
                Assert.Equal(shiftUid, ev[0]["entity_uid"]);
                Assert.Equal(cashierUid, (string)opened["cashier_uid"]);
                Assert.Equal(100000L, (long)opened["opening_amount"]);
                Assert.Equal("local", (string)opened["opened_via"]);

                var s = Payload(ev[1]);
                Assert.Equal(sale.Uid, ev[1]["entity_uid"]);
                Assert.Equal(sale.SaleNumber, (string)s["sale_number"]);
                Assert.Equal(shiftUid, (string)s["shift_uid"]);
                Assert.Equal(1500000L, (long)s["subtotal"]);
                Assert.Equal(1000L, (long)s["discount_bp"]);
                Assert.Equal(150000L, (long)s["discount"]);
                Assert.Equal(1350000L, (long)s["total"]);
                Assert.Equal("cash", (string)s["payment_method"]);
                var item = (JObject)s["items"][0];
                Assert.Equal(sale.Items[0].Uid, (string)item["item_uid"]);
                Assert.Equal(e.Scalar($"SELECT uid FROM catalog_items WHERE id={e.MouseId}"), (string)item["catalog_item_uid"]);
                Assert.Equal(3L, (long)item["quantity"]);
                Assert.Equal(500000L, (long)item["unit_price"]);
                Assert.Equal(350000L, (long)item["unit_cost"]);
                Assert.Equal(1350000L, (long)item["line_total"]);
                Assert.Equal("M185", (string)item["sku"]);

                var r = Payload(ev[3]);
                Assert.Equal(refund.Uid, ev[3]["entity_uid"]);
                Assert.Equal(sale.Uid, (string)r["original_sale_uid"]);
                Assert.Equal(shiftUid, (string)r["shift_uid"]);           // возврат в смене кассира (Р20)
                Assert.Equal(ownerUid, (string)r["user_uid"]);            // исполнитель — владелец
                Assert.Equal(450000L, (long)r["amount"]);
                Assert.Equal(sale.Items[0].Uid, (string)r["items"][0]["sale_item_uid"]);

                var out_ = Payload(ev[4]);
                Assert.Equal("out", (string)out_["direction"]);
                Assert.Equal(ownerUid, (string)out_["user_uid"]);
                Assert.Equal(shiftUid, (string)out_["shift_uid"]);

                var closed = Payload(ev[5]);
                Assert.Equal(shiftUid, ev[5]["entity_uid"]);
                Assert.Equal(1030000L, (long)closed["expected_amount"]); // 1000 + 13500 + 500 − 4500 − 200
                Assert.Equal(1030000L, (long)closed["actual_amount"]);
                Assert.Equal(0L, (long)closed["difference"]);
                Assert.Equal("counted_local", (string)closed["close_mode"]);
                Assert.Equal(cashierUid, (string)closed["closed_by_uid"]);
            }
        }

        [Fact]
        public void Failed_operation_leaves_no_event_and_does_not_consume_a_sequence_number()
        {
            using (var e = new Env())
            {
                e.Shifts.Open(e.Cashier, Money.Zero);
                e.Exec("CREATE TRIGGER test_fail_audit BEFORE INSERT ON audit_log BEGIN SELECT RAISE(ABORT, 'audit down'); END;");
                Assert.Throws<SQLiteException>(() => e.Sell(e.Cashier, 1));
                e.Exec("DROP TRIGGER test_fail_audit");
                Assert.Single(e.Events());
                Assert.Equal("1", e.Scalar("SELECT value FROM app_meta WHERE key='outbox_last_seq'"));

                // Сбой записи события откатывает саму продажу.
                e.Exec("CREATE TRIGGER test_fail_outbox BEFORE INSERT ON sync_outbox BEGIN SELECT RAISE(ABORT, 'outbox down'); END;");
                Assert.Throws<SQLiteException>(() => e.Sell(e.Cashier, 1));
                Assert.Equal("0", e.Scalar("SELECT COUNT(*) FROM sales"));
                e.Exec("DROP TRIGGER test_fail_outbox");

                e.Sell(e.Cashier, 1);
                Assert.Equal(new long[] { 1, 2 }, e.Events().Select(x => Convert.ToInt64(x["seq"])).ToArray());
            }
        }

        [Fact]
        public void Sequence_survives_restart_and_is_not_reused_after_old_events_are_removed()
        {
            using (var e = new Env())
            {
                e.Shifts.Open(e.Cashier, Money.Zero);
                e.Sell(e.Cashier, 1);
                // Подтверждённые события позже удаляются очисткой (90 дней) — номер всё равно не должен повториться.
                e.Exec("UPDATE sync_outbox SET status='acked'; DELETE FROM sync_outbox;");

                // «Перезапуск»: новые объекты поверх того же файла.
                var db = new Db(Path.Combine(e.T.Dir, "Data", "notiki-kassa.db"));
                var audit = new AuditLogRepository(db, e.Clock);
                var shifts = new ShiftService(new ShiftRepository(db), audit, e.Clock);
                shifts.CashIn(e.Cashier, Money.FromTenge(1), "после перезапуска");

                var ev = e.Events();
                Assert.Single(ev);
                Assert.Equal(3L, Convert.ToInt64(ev[0]["seq"]));
            }
        }

        [Fact]
        public void Same_record_cannot_get_two_events_of_the_same_type()
        {
            using (var e = new Env())
            {
                e.Shifts.Open(e.Cashier, Money.Zero);
                var uid = e.Scalar("SELECT entity_uid FROM sync_outbox WHERE event_type='shift.opened'");
                Assert.Throws<SQLiteException>(() => e.Exec(
                    $"INSERT INTO sync_outbox(seq,event_uid,event_type,schema_version,entity_uid,occurred_at,payload,payload_sha256,created_at) VALUES(99,'x','shift.opened',1,'{uid}','t','{{}}','h','t')"));
            }
        }

        [Fact]
        public void Only_one_open_shift_per_terminal_even_when_written_around_the_program()
        {
            using (var e = new Env())
            {
                e.Shifts.Open(e.Cashier, Money.Zero);
                Assert.Throws<ValidationException>(() => e.Shifts.Open(e.Owner, Money.Zero));
                Assert.Throws<SQLiteException>(() => e.Exec(
                    $"INSERT INTO kassa_shifts(cashier_id,opening_amount_minor,opened_at,status) VALUES({e.Owner.Id},0,'2026-01-01T00:00:00.000Z','open')"));
                Assert.Equal("1", e.Scalar("SELECT COUNT(*) FROM kassa_shifts WHERE status='open'"));
                Assert.Single(e.Events()); // отказ не оставил события
            }
        }

        [Fact]
        public void Owner_cannot_sell_in_cashiers_shift()
        {
            using (var e = new Env())
            {
                e.Shifts.Open(e.Cashier, Money.Zero);
                Assert.Throws<ValidationException>(() => e.Sell(e.Owner, 1));
            }
        }

        [Fact]
        public void Database_with_legacy_parallel_open_shifts_still_migrates_and_extra_shifts_can_be_closed()
        {
            using (var e = new Env())
            {
                // Состояние базы прежней версии: триггеров нет, открыты смены двух кассиров одновременно.
                var cashier2 = new UserService(new UserRepository(e.T.Db), new AuditLogRepository(e.T.Db, e.Clock), e.Clock, 100, e.ShiftRepo)
                    .CreateCashier(e.Owner, "Бота", "bota", "5678");
                e.Exec("DROP TRIGGER trg_one_open_shift_insert; DROP TRIGGER trg_one_open_shift_update;");
                e.Exec($"INSERT INTO kassa_shifts(cashier_id,opening_amount_minor,opened_at,status) VALUES({e.Cashier.Id},0,'2026-11-01T08:00:00.000Z','open')");
                e.Exec($"INSERT INTO kassa_shifts(cashier_id,opening_amount_minor,opened_at,status) VALUES({cashier2.Id},0,'2026-11-01T09:00:00.000Z','open')");

                // Сама миграция 010 не падает на таких данных.
                var asm = typeof(Db).Assembly;
                var name = asm.GetManifestResourceNames().Single(n => n.EndsWith("010_one_open_shift_per_terminal.sql"));
                using (var s = asm.GetManifestResourceStream(name)) using (var rd = new StreamReader(s)) e.Exec(rd.ReadToEnd());

                Assert.Equal("2", e.Scalar("SELECT COUNT(*) FROM kassa_shifts WHERE status='open'"));
                var cashierShift = e.ShiftRepo.GetOpenForUser(e.Cashier.Id);
                // У владельца своей смены нет, а открытых две — смену за него не угадываем.
                Assert.Throws<ValidationException>(() => e.Shifts.CurrentForCashOperations(e.Owner));
                Assert.Equal(cashierShift.Id, e.Shifts.CurrentForCashOperations(e.Cashier).Id); // у кассира — его смена

                // Лишняя смена закрывается обычным порядком; после этого текущая смена кассы однозначна.
                e.Shifts.CloseShiftOf(e.Owner, e.ShiftRepo.GetOpenForUser(cashier2.Id).Id, Money.Zero);
                Assert.Equal(cashierShift.Id, e.Shifts.CurrentForCashOperations(e.Owner).Id);
                Assert.Throws<ValidationException>(() => e.Shifts.Open(e.Owner, Money.Zero));
            }
        }
    }
}
