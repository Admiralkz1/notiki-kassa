using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notikikassa.Core;
using Notikikassa.Core.Backup;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Notikikassa.Core.Sync;
using Xunit;

namespace Notikikassa.Data.Tests
{
    /// <summary>Шаг 1.3 на реальной SQLite: очередь, выгрузка истории, режимы кассы, восстановление копии, контракт формата.</summary>
    public class SyncDataTests
    {
        private class Clock : IClock { public DateTime UtcNow { get; set; } = new DateTime(2026, 11, 26, 9, 0, 0, DateTimeKind.Utc); }

        private class Keys : IDeviceKeyStore
        {
            public string Token; public string Load() => Token; public void Save(string t) => Token = t; public void Delete() => Token = null;
        }

        /// <summary>CRM, которая принимает всё (или отвечает заданной ошибкой).</summary>
        private class Crm : ISyncTransport
        {
            public SyncTransportException Fail; public long MaxSeq; public List<OutboxEvent> Received = new List<OutboxEvent>();
            public EnrollResult Enroll(string u, string code, string db, string tc, string v, int s) =>
                new EnrollResult { DevicePublicId = "01DEV", Token = "tok", ServerTimeUtc = DateTime.UtcNow };
            public HeartbeatResult Heartbeat(SyncCredentials c, HeartbeatRequest r)
            {
                if (Fail != null) throw Fail;
                return new HeartbeatResult { ServerTimeUtc = DateTime.UtcNow, MaxSeq = MaxSeq };
            }
            public EventsResult SendEvents(SyncCredentials c, IList<OutboxEvent> events)
            {
                if (Fail != null) throw Fail;
                Received.AddRange(events);
                var r = new EventsResult();
                foreach (var e in events) r.Results.Add(new EventResult { EventUid = e.EventUid, Status = EventResultStatus.Accepted });
                MaxSeq = Math.Max(MaxSeq, events.Max(e => e.Seq));
                return r;
            }
            public void SendCatalogImport(SyncCredentials c, string body) { }
            public void SendStaffImport(SyncCredentials c, string body) { }
            public ChangesPage GetChanges(SyncCredentials c, long cursor, int limit) => new ChangesPage { NextCursor = cursor };
            public CommandsPage GetCommands(SyncCredentials c) => new CommandsPage { ServerTimeUtc = DateTime.UtcNow };
            public void ReportCommand(SyncCredentials c, string uid, string status, string code, string json, string eventUid) { }
            public ReconcilePage GetReconcileEvents(SyncCredentials c, long after, int limit) => new ReconcilePage { MaxSeq = MaxSeq, NextAfterSeq = after };
        }

        private class Env : IDisposable
        {
            public TempDb T = new TempDb(); public Clock Clock = new Clock(); public AppPaths Paths;
            public User Owner, Cashier; public long ItemId;
            public SaleService Sales; public ShiftService Shifts; public RefundService Refunds; public AuthService Auth;
            public OutboxRepository Outbox; public SyncStateStore State; public Keys Keys = new Keys(); public Crm Crm = new Crm(); public SyncEngine Engine;
            public AppMetaRepository Meta;

            public Env()
            {
                Paths = new AppPaths(T.Dir); Paths.EnsureCreated();
                new MigrationRunner(T.Db).Migrate();
                var users = new UserRepository(T.Db); var audit = new AuditLogRepository(T.Db, Clock);
                var shiftRepo = new ShiftRepository(T.Db);
                Auth = new AuthService(users, audit, Clock, new LoginThrottle(Clock), 100);
                Owner = Auth.CreateOwner("Владелец", "owner", "1234");
                Cashier = new UserService(users, audit, Clock, 100, shiftRepo).CreateCashier(Owner, "Айдар", "aidar", "5678");
                var catalogRepo = new CatalogRepository(T.Db);
                var cat = new CatalogService(new CategoryRepository(T.Db), catalogRepo, audit, Clock);
                var c = cat.SaveCategory(Owner, new Category { Name = "Мыши" });
                ItemId = cat.Save(Owner, new CatalogItem { Name = "Мышь", Sku = "M185", CategoryId = c.Id, SalePrice = Money.FromTenge(5000), PurchasePrice = Money.FromTenge(3500) }).Id;
                Sales = new SaleService(catalogRepo, new SaleRepository(T.Db), shiftRepo, audit, Clock);
                Shifts = new ShiftService(shiftRepo, audit, Clock) { Reauth = Auth };
                Refunds = new RefundService(new RefundRepository(T.Db), new SaleQueryRepository(T.Db), shiftRepo, audit, Clock);
                Meta = new AppMetaRepository(T.Db); Meta.SaveIdentity("Главный", "A1");
                Outbox = new OutboxRepository(T.Db); State = new SyncStateStore(Meta);
                Engine = new SyncEngine(Outbox, State, Keys, Crm, Clock, audit, new HistoryBackfill(T.Db), "1.1.0", 12, () => 0.5);
            }

            public Sale Sell(User u, int qty = 1, PaymentMethod m = PaymentMethod.Cash)
            {
                var cart = new Cart(); var i = new CatalogRepository(T.Db).GetById(ItemId); cart.Add(i); cart.SetQuantity(i.Id, qty);
                return Sales.Complete(u, cart, m);
            }

            public long Count(string sql) { using (var c = T.Db.Open()) using (var cmd = c.CreateCommand()) { cmd.CommandText = sql; return Convert.ToInt64(cmd.ExecuteScalar()); } }
            public void Dispose() => T.Dispose();
        }

        [Fact]
        public void Offline_sales_stay_queued_then_go_to_crm_after_registration_without_duplicates()
        {
            using (var e = new Env())
            {
                // До регистрации и без сети касса работает, события копятся.
                e.Shifts.Open(e.Cashier, Money.FromTenge(1000));
                e.Sell(e.Cashier, 2); e.Sell(e.Cashier, 1);
                Assert.Equal(SyncRunOutcome.NotRegistered, e.Engine.RunOnce().Outcome);
                Assert.Equal(3, e.Outbox.PendingCount());

                // Регистрация: история уже в очереди (с 1.1), повторно не добавляется.
                Assert.Equal(0, e.Engine.Enroll(e.Owner, "https://crm-dev.notiki.kz", "CODE123456"));
                e.Crm.Fail = new SyncTransportException(SyncFailureKind.Transient, "Нет связи");
                Assert.Equal(SyncRunOutcome.Offline, e.Engine.RunOnce().Outcome);
                e.Sell(e.Cashier, 1);                                   // офлайн-продажа после регистрации
                Assert.Equal(4, e.Outbox.PendingCount());

                e.Crm.Fail = null;
                e.Clock.UtcNow = e.Clock.UtcNow.AddMinutes(1);
                Assert.Equal(SyncRunOutcome.Ok, e.Engine.RunOnce().Outcome);
                Assert.Equal(0, e.Outbox.PendingCount());
                Assert.Equal(new long[] { 1, 2, 3, 4 }, e.Crm.Received.Select(x => x.Seq).ToArray());
                Assert.Equal(4, e.Count("SELECT COUNT(*) FROM sync_outbox WHERE status='acked'"));
                Assert.All(e.Crm.Received, x => Assert.Equal(OutboxWriter.Sha256Hex(x.Payload), x.PayloadSha256));
            }
        }

        [Fact]
        public void Queue_and_state_survive_a_restart()
        {
            using (var e = new Env())
            {
                e.Engine.Enroll(e.Owner, "https://crm-dev.notiki.kz", "CODE123456");
                e.Shifts.Open(e.Cashier, Money.Zero);
                e.Crm.Fail = new SyncTransportException(SyncFailureKind.Transient, "Нет связи");
                e.Engine.RunOnce();

                var db = new Db(Path.Combine(e.T.Dir, "Data", "notiki-kassa.db"));
                var state = new SyncStateStore(new AppMetaRepository(db));
                var outbox = new OutboxRepository(db);
                Assert.Equal("https://crm-dev.notiki.kz", state.BaseUrl);
                Assert.Equal("01DEV", state.DevicePublicId);
                Assert.Equal("Нет связи", state.LastSyncError);
                Assert.Equal(1, outbox.PendingCount());
                Assert.Equal(1, outbox.LocalMaxSeq());
            }
        }

        [Fact]
        public void Unknown_history_kind_cannot_be_counted_as_queued()
        {
            using (var e = new Env())
            using (var c = e.T.Db.Open())
                Assert.Throws<System.InvalidOperationException>(() => HistoryBackfill.EnqueueHistorical(c, "unknown", 1));
        }

        [Fact]
        public void History_crosses_batch_boundaries_without_reordering_ties_or_replaying_existing_events()
        {
            using (var e = new Env())
            {
                e.Shifts.Open(e.Cashier, Money.FromTenge(1000));
                var ids = new List<long>();
                for (var i = 0; i < HistoryBackfill.BatchSize * 2 + 1; i++)
                    ids.Add(e.Sell(e.Cashier).Id);
                using (var c = e.T.Db.Open())
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM sync_outbox WHERE event_type='sale.completed'";
                    cmd.ExecuteNonQuery();
                }
                var backfill = new HistoryBackfill(e.T.Db);
                Assert.Equal(ids.Count, backfill.Run());
                Assert.Equal(0, backfill.Run());
                var actual = new List<long>();
                using (var c = e.T.Db.Open())
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "SELECT s.id FROM sync_outbox o JOIN sales s ON s.uid=o.entity_uid WHERE o.event_type='sale.completed' ORDER BY o.seq";
                    using (var reader = cmd.ExecuteReader())
                        while (reader.Read()) actual.Add(reader.GetInt64(0));
                }
                Assert.Equal(ids.ToArray(), actual.ToArray());
            }
        }

        [Fact]
        public void History_from_before_the_outbox_is_queued_once_in_chronological_order()
        {
            using (var e = new Env())
            {
                e.Shifts.Open(e.Cashier, Money.FromTenge(1000));
                var sale = e.Sell(e.Cashier, 3);
                e.Clock.UtcNow = e.Clock.UtcNow.AddMinutes(5);
                e.Refunds.Refund(e.Owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = sale.Items[0].Id, Quantity = 1 } }, "брак");
                e.Clock.UtcNow = e.Clock.UtcNow.AddMinutes(5);
                e.Shifts.Close(e.Cashier, Money.FromTenge(11000));
                // Как будто эти операции сделаны версией без очереди: событий нет.
                // Прежняя версия не знала и того, кто закрыл смену (колонка closed_by_user_id появилась в 012).
                using (var c = e.T.Db.Open()) using (var cmd = c.CreateCommand()) { cmd.CommandText = "DELETE FROM sync_outbox; UPDATE kassa_shifts SET closed_by_user_id = NULL"; cmd.ExecuteNonQuery(); }

                var added = new HistoryBackfill(e.T.Db).Run();
                Assert.Equal(4, added);
                Assert.Equal(0, new HistoryBackfill(e.T.Db).Run());   // повторно — ничего
                var types = new List<string>();
                using (var c = e.T.Db.Open()) using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "SELECT event_type, payload FROM sync_outbox ORDER BY seq";
                    using (var r = cmd.ExecuteReader()) while (r.Read()) { types.Add(r.GetString(0)); if (r.GetString(0) == "shift.closed") Assert.Null((string)JObject.Parse(r.GetString(1))["closed_by_uid"]); }
                }
                Assert.Equal(new[] { "shift.opened", "sale.completed", "refund.created", "shift.closed" }, types.ToArray());
                Assert.Equal(8, e.Outbox.LocalMaxSeq());                // номера не переиспользуются
            }
        }

        [Fact]
        public void Revoked_terminal_forbids_sales_refunds_opening_and_cash_in_but_owner_can_close_and_withdraw_with_password()
        {
            using (var e = new Env())
            {
                e.Shifts.Open(e.Cashier, Money.FromTenge(5000));
                var sale = e.Sell(e.Cashier, 1, PaymentMethod.KaspiTransfer);
                e.Engine.Enroll(e.Owner, "https://crm-dev.notiki.kz", "CODE123456");
                e.Crm.Fail = new SyncTransportException(SyncFailureKind.Revoked, "Доступ кассы отозван", 401, "device_revoked");
                e.Engine.RunOnce();
                Assert.True(e.State.TerminalBlocked);
                var pendingBefore = e.Outbox.PendingCount();

                Assert.Throws<ValidationException>(() => e.Sell(e.Cashier, 1));
                Assert.Throws<ValidationException>(() => e.Refunds.RefundFull(e.Owner, sale.Id, "брак"));
                Assert.Throws<ValidationException>(() => e.Shifts.CashIn(e.Cashier, Money.FromTenge(1), "размен"));
                Assert.Throws<ValidationException>(() => e.Shifts.CashOut(e.Cashier, Money.FromTenge(1), "x"));            // кассиру нельзя
                Assert.Throws<ValidationException>(() => e.Shifts.CashOut(e.Owner, Money.FromTenge(1), "x"));              // владельцу — только с паролем
                Assert.Throws<ValidationException>(() => e.Shifts.CashOut(e.Owner, Money.FromTenge(1), "x", "wrong"));     // неверный пароль

                var m = e.Shifts.CashOut(e.Owner, Money.FromTenge(1000), "сдача наличных", "1234");
                Assert.NotEqual(0, m.Id);
                var shift = e.Shifts.CurrentForCashOperations(e.Owner);
                var closed = e.Shifts.CloseShiftOf(e.Owner, shift.Id, Money.FromTenge(4000), "1234");
                Assert.Equal(ShiftStatus.Closed, closed.Status);
                Assert.Throws<ValidationException>(() => e.Shifts.Open(e.Cashier, Money.Zero));

                // Всё записано в аудит и очередь; данные и очередь не потеряны.
                Assert.Equal(pendingBefore + 2, e.Outbox.PendingCount());
                Assert.Equal(2, e.Count("SELECT COUNT(*) FROM audit_log WHERE action='reauth:revoked_terminal'"));

                // Повторная регистрация снимает блокировку.
                e.Crm.Fail = null;
                e.Engine.Enroll(e.Owner, "https://crm-dev.notiki.kz", "NEWCODE123");
                Assert.False(e.State.TerminalBlocked);
                e.Shifts.Open(e.Cashier, Money.Zero);
            }
        }

        [Fact]
        public void No_internet_never_blocks_anything()
        {
            using (var e = new Env())
            {
                e.Engine.Enroll(e.Owner, "https://crm-dev.notiki.kz", "CODE123456");
                e.Crm.Fail = new SyncTransportException(SyncFailureKind.Transient, "Нет связи");
                e.Engine.RunOnce();
                var shift = e.Shifts.Open(e.Cashier, Money.FromTenge(1000));
                var sale = e.Sell(e.Cashier, 1);
                e.Shifts.CashIn(e.Cashier, Money.FromTenge(100), "размен");
                e.Shifts.CashOut(e.Cashier, Money.FromTenge(100), "инкассация");
                e.Refunds.RefundFull(e.Owner, sale.Id, "брак");
                e.Shifts.Close(e.Cashier, Money.FromTenge(1000));
                Assert.False(e.State.TerminalBlocked);
                Assert.Equal(6, e.Outbox.PendingCount());
            }
        }

        [Fact]
        public void Restoring_a_backup_of_a_registered_kassa_blocks_money_operations_until_crm_confirms_nothing_is_missing()
        {
            using (var e = new Env())
            {
                e.Engine.Enroll(e.Owner, "https://crm-dev.notiki.kz", "CODE123456");
                var backup = new BackupService(e.Paths, e.T.Db, new SettingsStore(e.Paths.SettingsFile), new MigrationRunner(e.T.Db), e.Clock, "test");
                var zip = backup.Create(BackupKind.Manual).LocalPath;
                e.Shifts.Open(e.Cashier, Money.Zero);
                e.Sell(e.Cashier, 1);
                e.Engine.RunOnce();                                     // CRM приняла 2 события
                Assert.Equal(2, e.Crm.MaxSeq);

                backup.Restore(zip, e.Owner.Id);                        // копия старше: в ней нет этих двух событий
                Assert.True(e.State.ReconcileRequired);
                Assert.Throws<ValidationException>(() => e.Shifts.Open(e.Cashier, Money.Zero));

                e.Engine.RunOnce();                                     // CRM знает больше: сверка остаётся обязательной (шаг 1.4)
                Assert.True(e.State.ReconcileRequired);
                Assert.DoesNotContain(e.Crm.Received, x => x.Seq > 2);

                // Если бы CRM ничего нового не получала, флаг снялся бы.
                e.Crm.MaxSeq = 0;
                e.Engine.RunOnce();
                Assert.False(e.State.ReconcileRequired);
            }
        }

        [Fact]
        public void Restoring_a_backup_of_an_unregistered_kassa_does_not_block()
        {
            using (var e = new Env())
            {
                var backup = new BackupService(e.Paths, e.T.Db, new SettingsStore(e.Paths.SettingsFile), new MigrationRunner(e.T.Db), e.Clock, "test");
                var zip = backup.Create(BackupKind.Manual).LocalPath;
                backup.Restore(zip, e.Owner.Id);
                Assert.False(e.State.ReconcileRequired);
                e.Shifts.Open(e.Cashier, Money.Zero);
            }
        }

        [Fact]
        public void Acked_events_are_pruned_after_90_days_only()
        {
            using (var e = new Env())
            {
                e.Shifts.Open(e.Cashier, Money.Zero);
                e.Sell(e.Cashier, 1);
                var due = e.Outbox.TakeDue(e.Clock.UtcNow, 10);
                e.Outbox.MarkAcked(due[0].EventUid, e.Clock.UtcNow.AddDays(-91));
                e.Outbox.MarkRejected(due[1].EventUid, "invalid_total");
                Assert.Equal(1, e.Outbox.PruneAcked(e.Clock.UtcNow.AddDays(-90)));
                Assert.Equal(1, e.Count("SELECT COUNT(*) FROM sync_outbox"));
                Assert.Single(e.Outbox.Rejected(10));
            }
        }

        [Fact]
        public void Kassa_payloads_have_exactly_the_fields_of_the_crm_reference_batch()
        {
            using (var e = new Env())
            {
                e.Shifts.Open(e.Cashier, Money.FromTenge(1000));
                var sale = e.Sell(e.Cashier, 3);
                e.Shifts.CashOut(e.Owner, Money.FromTenge(200), "инкассация");
                e.Refunds.Refund(e.Owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = sale.Items[0].Id, Quantity = 1 } }, "брак");
                e.Shifts.Close(e.Cashier, Money.FromTenge(11000));

                var fixture = JObject.Parse(File.ReadAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Fixtures", "events-batch-v2.json")));
                var reference = fixture["events"].ToDictionary(x => (string)x["type"], x => JObject.Parse((string)x["payload"]));
                var envelopeKeys = ((JObject)fixture["events"][0]).Properties().Select(p => p.Name).OrderBy(x => x).ToArray();

                var ours = e.Outbox.TakeDue(e.Clock.UtcNow.AddDays(1), 100);
                Assert.Equal(reference.Keys.OrderBy(x => x), ours.Select(x => x.EventType).Distinct().OrderBy(x => x));
                foreach (var ev in ours)
                {
                    var p = JObject.Parse(ev.Payload);
                    Assert.Equal(FieldNames(reference[ev.EventType]), FieldNames(p));
                    if (p["items"] != null) Assert.Equal(FieldNames((JObject)reference[ev.EventType]["items"][0]), FieldNames((JObject)p["items"][0]));
                    Assert.Equal(3, ev.SchemaVersion);
                }
                // Конверт, который собирает HTTP-клиент, — те же поля, что в эталоне.
                Assert.Equal(new[] { "entity_uid", "event_uid", "occurred_at", "payload", "payload_sha256", "schema_version", "seq", "type", "user_uid" }, envelopeKeys);
            }
        }

        private static string[] FieldNames(JObject o) => o.Properties().Select(p => p.Name).OrderBy(x => x, StringComparer.Ordinal).ToArray();
    }
}
