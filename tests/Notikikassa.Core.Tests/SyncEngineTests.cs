using System;
using System.Collections.Generic;
using System.Linq;
using Notikikassa.Core;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Notikikassa.Core.Sync;
using Xunit;

namespace Notikikassa.Core.Tests
{
    /// <summary>Обмен с CRM (шаг 1.3): автономность, подтверждение, отказы, отзыв, сверка, повторы.</summary>
    public class SyncEngineTests
    {
        private class FakeOutbox : IOutboxStore
        {
            public class Row { public OutboxEvent E; public string Status = "pending"; public DateTime? Next; public string Error; public DateTime? AckedAt; }
            public List<Row> Rows = new List<Row>();
            public long Counter;
            public Row Add(string type = "sale.completed")
            {
                var r = new Row { E = new OutboxEvent { Seq = ++Counter, EventUid = Guid.NewGuid().ToString(), EventType = type, SchemaVersion = 1, EntityUid = Guid.NewGuid().ToString("N"), Payload = "{}", PayloadSha256 = "h" } };
                Rows.Add(r); return r;
            }
            public IList<OutboxEvent> TakeDue(DateTime now, int limit) =>
                Rows.Where(r => r.Status == "pending" && (r.Next == null || r.Next <= now)).OrderBy(r => r.E.Seq).Take(limit).Select(r => r.E).ToList();
            private Row Find(string uid) => Rows.Single(r => r.E.EventUid == uid);
            public void MarkAcked(string uid, DateTime at) { var r = Find(uid); r.Status = "acked"; r.AckedAt = at; }
            public void MarkRejected(string uid, string error) { var r = Find(uid); r.Status = "rejected"; r.Error = error; }
            public void MarkRetry(string uid, int attempts, DateTime next, string error) { var r = Find(uid); r.E.Attempts = attempts; r.Next = next; r.Error = error; }
            public long LocalMaxSeq() => Counter;
            public int PendingCount() => Rows.Count(r => r.Status == "pending");
            public IList<RejectedEvent> Rejected(int limit) => Rows.Where(r => r.Status == "rejected").Select(r => new RejectedEvent { Seq = r.E.Seq, EventType = r.E.EventType, Error = r.Error }).ToList();
            public int PruneAcked(DateTime olderThan) => Rows.RemoveAll(r => r.Status == "acked" && r.AckedAt < olderThan);
        }

        private class FakeState : ISyncStateStore
        {
            public string BaseUrl { get; set; }
            public string DevicePublicId { get; set; }
            public bool TerminalBlocked { get; set; }
            public bool ReconcileRequired { get; set; }
            public DateTime? LastSyncOkUtc { get; set; }
            public string LastSyncError { get; set; }
            public long ServerTimeOffsetMs { get; set; }
            public DateTime? LastPruneUtc { get; set; }
            public bool ImportSent { get; set; }
            public bool StaffImportSent { get; set; }
            public string PendingCatalogJson { get; set; }
            public long ReconciledMaxSeq { get; set; }
            public string ReconcileProblem { get; set; }
            public string DatabaseId => "ab".PadRight(32, 'a');
            public string TerminalCode { get; set; } = "A1";
        }

        private class FakeKeys : IDeviceKeyStore
        {
            public string Token;
            public string Load() => Token;
            public void Save(string token) => Token = token;
            public void Delete() => Token = null;
        }

        private class FakeBackfill : IHistoryBackfill { public int Runs; public int Run() { Runs++; return 7; } }

        private class FakeTransport : ISyncTransport, ISerializedAssignmentTransport
        {
            public Func<IList<OutboxEvent>, EventsResult> OnEvents;
            public SyncTransportException HeartbeatFails, EventsFail;
            public long CrmMaxSeq; public bool CrmReconcile { get; set; }
            public List<int> BatchSizes = new List<int>();
            public HeartbeatRequest LastHeartbeat;
            public List<string> Imports = new List<string>();
            public SyncTransportException ImportFails;
            public bool LoseCatalogReply;
            public List<ChangesPage> Pages = new List<ChangesPage>();
            public List<long> ChangeCursors = new List<long>();
            public IList<SerializedAssignment> ActiveAssignments = new List<SerializedAssignment>();
            public IList<SerializedAssignment> GetSerializedAssignments(SyncCredentials c) => ActiveAssignments;
            public void SendCatalogImport(SyncCredentials c, string body) { if (ImportFails != null) throw ImportFails; Imports.Add("catalog:" + body); if (LoseCatalogReply) throw new SyncTransportException(SyncFailureKind.Transient, "lost"); }
            public void SendStaffImport(SyncCredentials c, string body) { if (ImportFails != null) throw ImportFails; Imports.Add("staff:" + body); }
            public CommandsPage Commands = new CommandsPage { ServerTimeUtc = new DateTime(2026, 11, 26, 10, 0, 1, DateTimeKind.Utc) };
            public List<string> Reports = new List<string>();
            public Func<string, string, SyncTransportException> ReportFails;
            public CommandsPage GetCommands(SyncCredentials c) => Commands;
            public void ReportCommand(SyncCredentials c, string uid, string status, string code, string json, string eventUid)
            {
                var ex = ReportFails?.Invoke(uid, status);
                if (ex != null) throw ex;
                Reports.Add(uid + ":" + status + ":" + code + (eventUid == null ? "" : ":" + eventUid));
            }
            public List<ReconcilePage> ReconcilePages = new List<ReconcilePage>();
            public List<long> ReconcileAfter = new List<long>();
            public ReconcilePage GetReconcileEvents(SyncCredentials c, long after, int limit)
            {
                ReconcileAfter.Add(after);
                var p = ReconcilePages.Count > 0 ? ReconcilePages[0] : new ReconcilePage { MaxSeq = CrmMaxSeq, NextAfterSeq = after };
                if (ReconcilePages.Count > 0) ReconcilePages.RemoveAt(0);
                return p;
            }
            public ChangesPage GetChanges(SyncCredentials c, long cursor, int limit)
            {
                ChangeCursors.Add(cursor);
                var page = Pages.Count > 0 ? Pages[0] : new ChangesPage { NextCursor = cursor };
                if (Pages.Count > 0) Pages.RemoveAt(0);
                return page;
            }
            public EnrollResult Enroll(string baseUrl, string code, string databaseId, string terminalCode, string appVersion, int schema)
            {
                if (code != "GOODCODE12") throw new SyncTransportException(SyncFailureKind.Refused, "Код регистрации неверен", 422, "enrollment_refused");
                return new EnrollResult { DevicePublicId = "01DEVICE", Token = "tok", ServerTimeUtc = new DateTime(2026, 11, 26, 10, 0, 5, DateTimeKind.Utc) };
            }
            public HeartbeatResult Heartbeat(SyncCredentials c, HeartbeatRequest r)
            {
                LastHeartbeat = r;
                if (HeartbeatFails != null) throw HeartbeatFails;
                return new HeartbeatResult { ServerTimeUtc = new DateTime(2026, 11, 26, 10, 0, 1, DateTimeKind.Utc), MaxSeq = CrmMaxSeq, ReconcileRequired = CrmReconcile };
            }
            public EventsResult SendEvents(SyncCredentials c, IList<OutboxEvent> events)
            {
                BatchSizes.Add(events.Count);
                if (EventsFail != null) throw EventsFail;
                if (OnEvents != null) return OnEvents(events);
                var r = new EventsResult();
                foreach (var e in events) r.Results.Add(new EventResult { EventUid = e.EventUid, Status = EventResultStatus.Accepted });
                CrmMaxSeq = Math.Max(CrmMaxSeq, events.Max(e => e.Seq));
                return r;
            }
        }

        private readonly FakeOutbox _outbox = new FakeOutbox();
        private readonly FakeState _state = new FakeState();
        private readonly FakeKeys _keys = new FakeKeys();
        private readonly FakeTransport _transport = new FakeTransport();
        private readonly FakeBackfill _backfill = new FakeBackfill();
        private readonly FakeAudit _audit = new FakeAudit();
        private readonly FakeClock _clock = new FakeClock { UtcNow = new DateTime(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc) };

        private SyncEngine Engine() => new SyncEngine(_outbox, _state, _keys, _transport, _clock, _audit, _backfill, "1.1.0", 11, () => 0.5);

        private class FakeChanges : IChangeFeedStore
        {
            public long Cursor { get; set; }
            public List<ChangeItem> Applied = new List<ChangeItem>();
            public Exception Fails;
            public void ApplyPage(IList<ChangeItem> items, long next) { if (Fails != null) throw Fails; Applied.AddRange(items); Cursor = next; }
        }

        private class FakeSerializedAssignments : ISerializedAssignmentStore
        {
            public IList<SerializedAssignment> Applied = new List<SerializedAssignment>();
            public IList<SerializedAssignment> ListActive() => Applied;
            public SerializedAssignment GetActive(string uid) => Applied.FirstOrDefault(x => x.AssignmentUid == uid);
            public void ApplyServerAssignments(IList<SerializedAssignment> assignments) => Applied = assignments.ToList();
        }

        private class FakeImports : IImportSource
        {
            public string CatalogImportJson(string databaseId) => "{\"database_id\":\"" + databaseId + "\",\"categories\":[],\"items\":[]}";
            public string StaffImportJson(string databaseId) => "{\"database_id\":\"" + databaseId + "\",\"staff\":[]}";
        }

        private readonly FakeChanges _changes = new FakeChanges();
        // ---------------- Команды владельца (шаг 1.4b) ----------------

        private class FakeCommandStore : IRemoteCommandStore
        {
            public Dictionary<string, RemoteCommandRecord> Rows = new Dictionary<string, RemoteCommandRecord>();
            public RemoteCommandRecord Get(string uid) => Rows.TryGetValue(uid, out var r) ? r : null;
            public void Save(RemoteCommandRecord r) => Rows[r.Uid] = r;
            public string EventUid(string type, string entity) => entity == null ? null : "ev-" + type + "-" + entity.Substring(0, 4);
            public bool AnyWaiting() => Rows.Values.Any(r => r.Status == "waiting");
        }

        private readonly FakeCommandStore _commandStore = new FakeCommandStore();
        private readonly FakeUsers _users = new FakeUsers();
        private readonly FakeShifts _shiftRepo = new FakeShifts();
        private bool _cart;

        private User AddCashier(bool needsPin = false)
        {
            var u = new User { Name = "Айдар", Login = "aidar", Role = Role.Cashier, IsActive = true, NeedsPin = needsPin, Uid = Identity.NewUid() };
            _users.Insert(u);
            return u;
        }

        private ShiftService ShiftSvc() => new ShiftService(_shiftRepo, _audit, _clock);

        private RemoteCommandProcessor Processor() =>
            new RemoteCommandProcessor(_transport, _commandStore, ShiftSvc(), _users, _clock, _state, _outbox, () => _cart, "1.1.0");

        private RemoteCommand Cmd(string type, string uid = null, int expiresInMinutes = 60) => new RemoteCommand
        {
            Uid = uid ?? Guid.NewGuid().ToString(), Type = type, IssuedAtUtc = _clock.UtcNow, ExpiresAtUtc = _clock.UtcNow.AddMinutes(expiresInMinutes),
            InitiatorPublicId = "01OWNER", InitiatorName = "Владелец"
        };

        private static SyncCredentials Cred() => new SyncCredentials { BaseUrl = "https://crm-dev.notiki.kz", Token = "tok", DatabaseId = "db" };

        [Fact]
        public void Remote_open_opens_a_shift_for_the_cashier_once_and_reports_the_event()
        {
            var cashier = AddCashier();
            var c = Cmd("shift.open"); c.TargetStaffUid = cashier.Uid; c.OpeningAmount = 100000;
            _transport.Commands.Commands.Add(c);
            Assert.Equal(1, Processor().Run(Cred()));
            var shift = _shiftRepo.Items.Single();
            Assert.Equal(cashier.Id, shift.CashierId);
            Assert.Equal("remote", shift.OpenedVia);
            Assert.Equal(c.Uid, shift.OpenedCommandUid);
            Assert.Null(_shiftRepo.Audits.Single().UserId);                 // инициатор из CRM — не локальный пользователь
            Assert.Contains("01OWNER", _shiftRepo.Audits.Single().Details);
            Assert.Equal(new[] { c.Uid + ":executing:", c.Uid + ":completed:ok:ev-shift.opened-" + shift.Uid.Substring(0, 4) }, _transport.Reports);

            // Повторно полученная команда не выполняется второй раз: итог уже отправлен.
            Processor().Run(Cred());
            Assert.Single(_shiftRepo.Items);
            Assert.Equal(2, _transport.Reports.Count);
        }

        [Fact]
        public void Remote_open_is_rejected_when_a_shift_is_open_or_the_cashier_has_no_pin()
        {
            var other = AddCashier();
            ShiftSvc().Open(other, Money.Zero);
            var noPin = AddCashier(needsPin: true);
            var busy = Cmd("shift.open"); busy.TargetStaffUid = other.Uid; busy.OpeningAmount = 0;
            _transport.Commands.Commands.Add(busy);
            Processor().Run(Cred());
            Assert.Contains(busy.Uid + ":rejected:already_open", _transport.Reports);

            _shiftRepo.Items.Clear(); _transport.Commands.Commands.Clear();
            var pin = Cmd("shift.open"); pin.TargetStaffUid = noPin.Uid; pin.OpeningAmount = 0;
            _transport.Commands.Commands.Add(pin);
            Processor().Run(Cred());
            Assert.Contains(pin.Uid + ":rejected:staff_needs_pin", _transport.Reports);
            Assert.Empty(_shiftRepo.Items);
        }

        [Fact]
        public void An_expired_command_is_never_executed_by_server_time()
        {
            var cashier = AddCashier();
            // Часы кассы отстают на 3 часа: по часам кассы команда ещё жива, по часам сервера — истекла.
            _transport.Commands.ServerTimeUtc = _clock.UtcNow.AddHours(3);
            var c = Cmd("shift.open", expiresInMinutes: 120); c.TargetStaffUid = cashier.Uid; c.OpeningAmount = 0;
            _transport.Commands.Commands.Add(c);
            Processor().Run(Cred());
            Assert.Empty(_shiftRepo.Items);
            Assert.Equal(new[] { c.Uid + ":expired:expired" }, _transport.Reports);
        }

        [Fact]
        public void When_crm_says_the_command_expired_the_kassa_does_not_execute_it()
        {
            var cashier = AddCashier();
            var c = Cmd("shift.open"); c.TargetStaffUid = cashier.Uid; c.OpeningAmount = 0;
            _transport.Commands.Commands.Add(c);
            _transport.ReportFails = (uid, status) => status == "executing" ? new SyncTransportException(SyncFailureKind.Refused, "Срок истёк", 409, "command_expired") : null;
            Processor().Run(Cred());
            Assert.Empty(_shiftRepo.Items);
            Assert.Equal("expired", _commandStore.Get(c.Uid).Status);
        }

        [Fact]
        public void Close_request_waits_for_the_current_receipt_then_blocks_operations()
        {
            var cashier = AddCashier();
            var shift = ShiftSvc().Open(cashier, Money.Zero);
            var c = Cmd("shift.request_close"); c.TargetShiftUid = shift.Uid;
            _transport.Commands.Commands.Add(c);
            _cart = true;
            var p = Processor();
            Assert.Equal(0, p.Run(Cred()));
            Assert.True(p.WaitingForCart);
            Assert.False(shift.CloseRequested);
            Assert.Equal(new[] { c.Uid + ":executing:" }, _transport.Reports);

            _cart = false;
            Assert.Equal(1, p.Run(Cred()));
            Assert.True(shift.CloseRequested);
            Assert.False(p.WaitingForCart);
            Assert.Contains("shift.close_requested:remote", _shiftRepo.Events);
            Assert.Equal(2, _transport.Reports.Count);
        }

        [Fact]
        public void Owner_counted_close_needs_a_request_and_closes_with_the_owners_amount()
        {
            var cashier = AddCashier();
            var shift = ShiftSvc().Open(cashier, Money.FromTenge(1000));
            var early = Cmd("shift.close"); early.TargetShiftUid = shift.Uid; early.Mode = "owner_counted"; early.ActualAmount = 90000;
            _transport.Commands.Commands.Add(early);
            Processor().Run(Cred());
            Assert.Contains(early.Uid + ":rejected:not_requested", _transport.Reports);
            Assert.Equal(ShiftStatus.Open, shift.Status);

            ShiftSvc().RequestClose(new RemoteInitiator { CommandUid = "x" }, shift.Uid);
            var close = Cmd("shift.close"); close.TargetShiftUid = shift.Uid; close.Mode = "owner_counted"; close.ActualAmount = 90000;
            _transport.Commands.Commands.Clear(); _transport.Commands.Commands.Add(close);
            Processor().Run(Cred());
            Assert.Equal(ShiftStatus.Closed, shift.Status);
            Assert.Equal("owner_counted", shift.CloseMode);
            Assert.Equal(Money.FromTenge(-100), shift.Difference);
            Assert.Equal(close.Uid, shift.ClosedCommandUid);
            Assert.StartsWith(close.Uid + ":completed:ok:ev-shift.closed", _transport.Reports.Last());
        }

        [Fact]
        public void Forced_close_without_count_keeps_the_actual_amount_unknown_and_needs_a_reason()
        {
            var cashier = AddCashier();
            var shift = ShiftSvc().Open(cashier, Money.FromTenge(1000));
            var noReason = Cmd("shift.close"); noReason.TargetShiftUid = shift.Uid; noReason.Mode = "forced_unverified";
            _transport.Commands.Commands.Add(noReason);
            Processor().Run(Cred());
            Assert.Contains(noReason.Uid + ":rejected:reason_required", _transport.Reports);

            var forced = Cmd("shift.close"); forced.TargetShiftUid = shift.Uid; forced.Mode = "forced_unverified"; forced.Reason = "кассир ушёл";
            _transport.Commands.Commands.Clear(); _transport.Commands.Commands.Add(forced);
            Processor().Run(Cred());
            Assert.Equal(ShiftStatus.Closed, shift.Status);
            Assert.Null(shift.ActualClosingAmount);
            Assert.Null(shift.Difference);
            Assert.Equal(Money.FromTenge(1000), shift.ExpectedClosingAmount);
            Assert.Equal(new[] { "shift.opened", "shift.close_requested:remote", "shift.closed:forced_unverified" }, _shiftRepo.Events);

            // Пересчёт позже — новая запись, закрытие не меняется.
            var owner = new User { Id = 50, Role = Role.Owner, IsActive = true };
            var count = ShiftSvc().RecordCount(owner, shift.Uid, Money.FromTenge(950));
            Assert.Equal(Money.FromTenge(-50), count.Difference);
            Assert.Null(shift.ActualClosingAmount);
            Assert.Throws<AccessDeniedException>(() => ShiftSvc().RecordCount(cashier, shift.Uid, Money.Zero));
        }

        [Fact]
        public void A_command_for_a_shift_that_already_changed_is_rejected_without_touching_money()
        {
            var cashier = AddCashier();
            var shift = ShiftSvc().Open(cashier, Money.Zero);
            ShiftSvc().Close(cashier, Money.Zero);
            var c = Cmd("shift.request_close"); c.TargetShiftUid = shift.Uid;
            _transport.Commands.Commands.Add(c);
            Processor().Run(Cred());
            Assert.Contains(c.Uid + ":rejected:state_changed", _transport.Reports);
        }

        [Fact]
        public void A_lost_report_is_sent_again_in_the_next_cycle()
        {
            _transport.Commands.Commands.Add(Cmd("sync.report", "u-sync"));
            var calls = 0;
            _transport.ReportFails = (uid, status) => status == "completed" && calls++ == 0 ? new SyncTransportException(SyncFailureKind.Transient, "обрыв") : null;
            Assert.Throws<SyncTransportException>(() => Processor().Run(Cred()));
            Assert.False(_commandStore.Get("u-sync").Reported);
            Processor().Run(Cred());
            Assert.True(_commandStore.Get("u-sync").Reported);
            Assert.Contains("u-sync:completed:ok", _transport.Reports);
        }

        // ---------------- Сверка (шаг 1.4b) ----------------

        private class FakeReconcile : IReconcileStore
        {
            public List<ReconcileEvent> Applied = new List<ReconcileEvent>();
            public long? CompletedAt; public IList<long[]> Lost;
            public Exception Fails;
            public IList<long> ApplyPage(IList<ReconcileEvent> events, IList<long[]> gaps)
            {
                if (Fails != null) throw Fails;
                Applied.AddRange(events);
                return new List<long>();
            }
            public void Complete(long maxSeq, IList<long[]> lost) { CompletedAt = maxSeq; Lost = lost; }
        }

        private readonly FakeReconcile _reconcile = new FakeReconcile();
        private SyncEngine ReconcileEngine() => new SyncEngine(_outbox, _state, _keys, _transport, _clock, _audit, _backfill, "1.1.0", 11, () => 0.5, reconcile: _reconcile);

        private static ReconcilePage RPage(long max, long next, bool more, long[][] missing = null, long[][] lost = null, params long[] seqs)
        {
            var p = new ReconcilePage { MaxSeq = max, NextAfterSeq = next, HasMore = more };
            foreach (var s in seqs) p.Events.Add(new ReconcileEvent { Seq = s, EventUid = "e" + s, Type = "sale.completed", Status = "accepted" });
            if (missing != null) p.Missing.AddRange(missing);
            if (lost != null) p.ConfirmedLost.AddRange(lost);
            return p;
        }

        [Fact]
        public void Reconciliation_restores_crm_events_and_finishes_only_without_gaps()
        {
            Register();
            _outbox.Counter = 100;
            _transport.CrmMaxSeq = 102;
            _transport.ReconcilePages.Add(RPage(102, 102, false, null, null, 101, 102));
            var r = ReconcileEngine().RunOnce();
            Assert.True(r.Reconciled);
            Assert.Equal(new long[] { 100 }, _transport.ReconcileAfter);
            Assert.Equal(new long[] { 101, 102 }, _reconcile.Applied.Select(e => e.Seq));
            Assert.Equal(102, _reconcile.CompletedAt);
            Assert.False(_state.ReconcileRequired);
            Assert.Equal(102, _state.ReconciledMaxSeq);
            Assert.Contains("reconcile_completed", _audit.Actions);
        }

        [Fact]
        public void Unconfirmed_missing_numbers_keep_the_kassa_in_reconciliation()
        {
            Register();
            _outbox.Counter = 100;
            _transport.CrmMaxSeq = 105;
            _transport.ReconcilePages.Add(RPage(105, 105, false, new[] { new long[] { 103, 104 } }, null, 101, 102, 105));
            ReconcileEngine().RunOnce();
            Assert.True(_state.ReconcileRequired);
            Assert.Null(_reconcile.CompletedAt);
            Assert.Contains("103–104", _state.ReconcileProblem);

            // Владелец подтвердил потерю в CRM — сверка завершается, потеря попадает в журнал кассы.
            _transport.ReconcilePages.Add(RPage(105, 105, false, new[] { new long[] { 103, 104 } }, new[] { new long[] { 103, 104 } }, 101, 102, 105));
            ReconcileEngine().RunOnce();
            Assert.False(_state.ReconcileRequired);
            Assert.Equal(105, _reconcile.CompletedAt);
            Assert.Equal(103, _reconcile.Lost.Single()[0]);
        }

        [Fact]
        public void A_reconciliation_error_stops_and_is_shown_without_advancing_anything()
        {
            Register();
            _outbox.Counter = 100;
            _transport.CrmMaxSeq = 101;
            _reconcile.Fails = new ValidationException("Номер продажи уже занят");
            _transport.ReconcilePages.Add(RPage(101, 101, false, null, null, 101));
            ReconcileEngine().RunOnce();
            Assert.True(_state.ReconcileRequired);
            Assert.Null(_reconcile.CompletedAt);
            Assert.Contains("остановлена", _state.ReconcileProblem);
        }

        [Fact]
        public void Heartbeat_reports_the_reconciled_number_to_crm()
        {
            Register();
            _state.ReconciledMaxSeq = 102;
            _outbox.Counter = 102;
            _transport.CrmMaxSeq = 102;
            ReconcileEngine().RunOnce();
            Assert.Equal(102, _transport.LastHeartbeat.ReconciledMaxSeq);
        }

        private SyncEngine FullEngine() => new SyncEngine(_outbox, _state, _keys, _transport, _clock, _audit, _backfill, "1.1.0", 11, () => 0.5, _changes, new FakeImports());

        private static ChangesPage Page(long next, bool more, params ChangeItem[] items)
        {
            var p = new ChangesPage { NextCursor = next, HasMore = more };
            p.Items.AddRange(items);
            return p;
        }

        [Fact]
        public void Each_sync_cycle_refreshes_only_the_serialized_assignments_returned_by_crm()
        {
            Register();
            _transport.ActiveAssignments.Add(new SerializedAssignment
            {
                AssignmentUid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                Generation = 2,
                InstanceUid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                CatalogItemUid = "cccccccccccccccccccccccccccccccc",
                InventoryCode = "INV-01",
                SalePrice = 500000,
                Capability = "opaque-secret"
            });
            var store = new FakeSerializedAssignments();
            var engine = new SyncEngine(_outbox, _state, _keys, _transport, _clock, _audit, _backfill, "1.1.0", 11, () => 0.5,
                changes: _changes, imports: new FakeImports(), serializedAssignments: store);

            var result = engine.RunOnce();

            Assert.Equal(SyncRunOutcome.Ok, result.Outcome);
            var assignment = Assert.Single(store.Applied);
            Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", assignment.AssignmentUid);
            Assert.Equal("opaque-secret", assignment.Capability);
        }

        [Fact]
        public void Catalog_and_staff_import_is_sent_once_after_registration()
        {
            Register();
            FullEngine().RunOnce();
            FullEngine().RunOnce();
            Assert.Equal(2, _transport.Imports.Count);
            Assert.StartsWith("staff:", _transport.Imports[0]);
            Assert.StartsWith("catalog:", _transport.Imports[1]);
            Assert.True(_state.ImportSent);
            Assert.Contains("crm_import_sent", _audit.Actions);
        }

        [Fact]
        public void Lost_catalog_reply_reuses_snapshot_and_skips_acknowledged_staff()
        {
            Register();
            _transport.LoseCatalogReply = true;
            FullEngine().RunOnce();
            Assert.True(_state.StaffImportSent);
            Assert.False(_state.ImportSent);
            Assert.Equal("catalog:" + _state.PendingCatalogJson, _transport.Imports[1]);
            _transport.LoseCatalogReply = false;
            FullEngine().RunOnce();
            Assert.Equal(3, _transport.Imports.Count);
            Assert.Equal(_transport.Imports[1], _transport.Imports[2]);
            Assert.True(_state.ImportSent);
            Assert.True(string.IsNullOrEmpty(_state.PendingCatalogJson));
        }

        [Fact]
        public void Refused_import_is_retried_next_time_and_does_not_stop_the_exchange()
        {
            Register();
            _outbox.Add();
            _transport.ImportFails = new SyncTransportException(SyncFailureKind.Refused, "слишком большой", 413);
            var r = FullEngine().RunOnce();
            Assert.Equal(SyncRunOutcome.Ok, r.Outcome);
            Assert.Equal(1, r.Acked);
            Assert.False(_state.ImportSent);
            Assert.Contains("Импорт каталога", _state.LastSyncError);
            _transport.ImportFails = null;
            FullEngine().RunOnce();
            Assert.True(_state.ImportSent);
        }

        [Fact]
        public void Change_pages_are_applied_in_order_with_the_cursor_until_no_more()
        {
            Register();
            _transport.Pages.Add(Page(2, true, new ChangeItem { Type = "category", Uid = "c1" }, new ChangeItem { Type = "catalog_item", Uid = "i1" }));
            _transport.Pages.Add(Page(3, false, new ChangeItem { Type = "staff", Uid = "s1" }));
            var r = FullEngine().RunOnce();
            Assert.Equal(new long[] { 0, 2 }, _transport.ChangeCursors);
            Assert.Equal(3, _changes.Cursor);
            Assert.Equal(3, r.ChangesApplied);
            Assert.Equal(new[] { "c1", "i1", "s1" }, _changes.Applied.Select(i => i.Uid));
        }

        [Fact]
        public void A_page_that_cannot_be_applied_keeps_the_cursor_and_is_shown()
        {
            Register();
            _changes.Cursor = 5;
            _changes.Fails = new ValidationException("Позиция из CRM ссылается на неизвестную категорию.");
            _transport.Pages.Add(Page(9, false, new ChangeItem { Type = "catalog_item", Uid = "i1" }));
            FullEngine().RunOnce();
            Assert.Equal(5, _changes.Cursor);
            Assert.Contains("неизвестную категорию", _state.LastSyncError);
        }

        [Fact]
        public void Changes_are_pulled_even_while_reconciliation_is_required()
        {
            Register();
            _state.ReconcileRequired = true;
            _transport.CrmReconcile = true;
            _transport.Pages.Add(Page(1, false, new ChangeItem { Type = "staff", Uid = "s1" }));
            FullEngine().RunOnce();
            Assert.Equal(1, _changes.Cursor);
        }

        [Fact]
        public void Without_network_the_last_received_catalog_stays_and_nothing_is_lost()
        {
            Register();
            _changes.Cursor = 7;
            _transport.HeartbeatFails = new SyncTransportException(SyncFailureKind.Transient, "нет сети");
            var r = FullEngine().RunOnce();
            Assert.Equal(SyncRunOutcome.Offline, r.Outcome);
            Assert.Empty(_transport.ChangeCursors);
            Assert.Equal(7, _changes.Cursor);
        }
        private void Register() { _keys.Token = "tok"; _state.BaseUrl = "https://crm-dev.notiki.kz"; }
        private static User Owner() => new User { Id = 1, Role = Role.Owner, IsActive = true };
        private static User Cashier() => new User { Id = 2, Role = Role.Cashier, IsActive = true };

        [Fact]
        public void Enrollment_by_owner_stores_token_outside_db_and_queues_history()
        {
            _state.TerminalBlocked = true;
            var queued = Engine().Enroll(Owner(), "https://crm-dev.notiki.kz/", "GOODCODE12");
            Assert.Equal(7, queued);
            Assert.Equal("tok", _keys.Token);
            Assert.Equal("https://crm-dev.notiki.kz", _state.BaseUrl);
            Assert.Equal("01DEVICE", _state.DevicePublicId);
            Assert.False(_state.TerminalBlocked);        // повторная регистрация снимает блокировку по отзыву
            Assert.Equal(5000, _state.ServerTimeOffsetMs);
            Assert.Contains("crm_enrolled", _audit.Actions);
        }

        [Fact]
        public void Enrollment_is_refused_for_cashier_http_url_missing_terminal_code_or_bad_code()
        {
            Assert.Throws<AccessDeniedException>(() => Engine().Enroll(Cashier(), "https://crm-dev.notiki.kz", "GOODCODE12"));
            Assert.Throws<ValidationException>(() => Engine().Enroll(Owner(), "http://crm-dev.notiki.kz", "GOODCODE12"));
            Assert.Throws<ValidationException>(() => Engine().Enroll(Owner(), "https://crm-dev.notiki.kz", "WRONG"));
            _state.TerminalCode = "";
            Assert.Throws<ValidationException>(() => Engine().Enroll(Owner(), "https://crm-dev.notiki.kz", "GOODCODE12"));
            Assert.Null(_keys.Token);
            Assert.Equal(0, _backfill.Runs);
        }

        [Fact]
        public void Not_registered_does_nothing()
        {
            _outbox.Add();
            Assert.Equal(SyncRunOutcome.NotRegistered, Engine().RunOnce().Outcome);
            Assert.Empty(_transport.BatchSizes);
        }

        [Fact]
        public void Accepted_duplicate_and_waiting_events_are_acked_rejected_ones_are_kept_for_the_owner()
        {
            Register();
            var a = _outbox.Add(); var d = _outbox.Add(); var p = _outbox.Add(); var r = _outbox.Add(); var c = _outbox.Add();
            _transport.OnEvents = ev => { var res = new EventsResult();
                res.Results.Add(new EventResult { EventUid = a.E.EventUid, Status = EventResultStatus.Accepted });
                res.Results.Add(new EventResult { EventUid = d.E.EventUid, Status = EventResultStatus.Duplicate });
                res.Results.Add(new EventResult { EventUid = p.E.EventUid, Status = EventResultStatus.PendingDependency });
                res.Results.Add(new EventResult { EventUid = r.E.EventUid, Status = EventResultStatus.Rejected, Code = "invalid_total", Message = "Итог не сходится" });
                res.Results.Add(new EventResult { EventUid = c.E.EventUid, Status = EventResultStatus.Conflict, Code = "event_uid_conflict" });
                return res; };

            var result = Engine().RunOnce();
            Assert.Equal(SyncRunOutcome.Ok, result.Outcome);
            Assert.Equal(new[] { "acked", "acked", "acked", "rejected", "rejected" }, new[] { a, d, p, r, c }.Select(x => x.Status).ToArray());
            Assert.Equal("invalid_total: Итог не сходится", r.Error);
            Assert.Equal(2, Engine().Status().Rejected.Count);
            Assert.Equal(_clock.UtcNow, _state.LastSyncOkUtc);

            // Отклонённые больше не отправляются автоматически.
            _transport.BatchSizes.Clear();
            Engine().RunOnce();
            Assert.Empty(_transport.BatchSizes);
        }

        [Fact]
        public void Without_network_everything_stays_queued_and_is_retried_later_with_growing_pauses()
        {
            Register();
            var e = _outbox.Add();
            _transport.HeartbeatFails = new SyncTransportException(SyncFailureKind.Transient, "Нет связи");
            var r = Engine().RunOnce();
            Assert.Equal(SyncRunOutcome.Offline, r.Outcome);
            Assert.False(_state.TerminalBlocked);         // нет интернета — это не отзыв
            Assert.Equal("pending", e.Status);
            Assert.Equal("Нет связи", _state.LastSyncError);

            // Связь появилась, но отправка пакета оборвалась: попытка считается, следующая — после паузы.
            _transport.HeartbeatFails = null;
            _transport.EventsFail = new SyncTransportException(SyncFailureKind.Transient, "Обрыв");
            Engine().RunOnce();
            Assert.Equal(1, e.E.Attempts);
            Assert.Equal(_clock.UtcNow + RetryPolicy.Delay(1, 0.5), e.Next);
            _transport.EventsFail = null;
            _transport.BatchSizes.Clear();
            Engine().RunOnce();
            Assert.Empty(_transport.BatchSizes);          // пауза ещё не прошла

            _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
            Engine().RunOnce();
            Assert.Equal("acked", e.Status);              // после восстановления связи событие ушло
        }

        [Fact]
        public void Event_missing_from_the_answer_is_retried_not_lost()
        {
            Register();
            var e1 = _outbox.Add(); var e2 = _outbox.Add();
            _transport.OnEvents = ev => { var r = new EventsResult(); r.Results.Add(new EventResult { EventUid = e1.E.EventUid, Status = EventResultStatus.Accepted }); return r; };
            Engine().RunOnce();
            Assert.Equal("acked", e1.Status);
            Assert.Equal("pending", e2.Status);
            Assert.Equal(1, e2.E.Attempts);
        }

        [Fact]
        public void Many_offline_sales_go_in_batches_of_100_in_order()
        {
            Register();
            for (var i = 0; i < 250; i++) _outbox.Add();
            Engine().RunOnce();
            Assert.Equal(new[] { 100, 100, 50 }, _transport.BatchSizes.ToArray());
            Assert.All(_outbox.Rows, r => Assert.Equal("acked", r.Status));
        }

        [Fact]
        public void Confirmed_revocation_blocks_the_terminal_and_keeps_the_queue()
        {
            Register();
            var e = _outbox.Add();
            _transport.HeartbeatFails = new SyncTransportException(SyncFailureKind.Revoked, "Доступ кассы отозван", 401, "device_revoked");
            Assert.Equal(SyncRunOutcome.Revoked, Engine().RunOnce().Outcome);
            Assert.True(_state.TerminalBlocked);
            Assert.Equal("pending", e.Status);
            Assert.Contains("terminal_revoked_received", _audit.Actions);
            Assert.Equal("tok", _keys.Token);              // ничего не удалено

            // Неизвестный токен — не отзыв: продажи не блокируются.
            _state.TerminalBlocked = false;
            _transport.HeartbeatFails = new SyncTransportException(SyncFailureKind.Unauthenticated, "Токен неверен", 401, "unauthenticated");
            Assert.Equal(SyncRunOutcome.Error, Engine().RunOnce().Outcome);
            Assert.False(_state.TerminalBlocked);
        }

        [Fact]
        public void Restored_database_is_detected_and_sending_stops_until_reconciliation()
        {
            Register();
            _outbox.Counter = 100;                         // локальный счётчик после восстановления копии
            var e = _outbox.Add();                         // seq 101 — в CRM уже есть 101…105
            _transport.CrmMaxSeq = 105;
            Engine().RunOnce();
            Assert.True(_state.ReconcileRequired);
            Assert.Empty(_transport.BatchSizes);           // новые события не отправляются: номера столкнутся
            Assert.Equal("pending", e.Status);
            Assert.Equal(101, _transport.LastHeartbeat.LocalMaxSeq);
        }

        [Fact]
        public void Seq_conflict_in_answer_switches_to_reconciliation()
        {
            Register();
            var e1 = _outbox.Add(); var e2 = _outbox.Add();
            _transport.OnEvents = ev => { var r = new EventsResult();
                r.Results.Add(new EventResult { EventUid = e1.E.EventUid, Status = EventResultStatus.SeqConflict, Code = "seq_conflict" });
                r.Results.Add(new EventResult { EventUid = e2.E.EventUid, Status = EventResultStatus.SeqConflict, Code = "seq_conflict" }); return r; };
            Engine().RunOnce();
            Assert.True(_state.ReconcileRequired);
            Assert.All(new[] { e1, e2 }, x => Assert.Equal("pending", x.Status));
        }

        [Fact]
        public void Reconcile_flag_after_restore_is_cleared_when_crm_has_nothing_newer()
        {
            Register();
            _state.ReconcileRequired = true;               // поставлен восстановлением копии
            _outbox.Counter = 50; _transport.CrmMaxSeq = 50;
            var e = _outbox.Add();
            Engine().RunOnce();
            Assert.False(_state.ReconcileRequired);
            Assert.Equal("acked", e.Status);
            Assert.Contains("reconcile_not_needed", _audit.Actions);
        }

        [Fact]
        public void Acked_events_are_pruned_after_90_days_pending_and_rejected_never()
        {
            Register();
            var old = _outbox.Add(); old.Status = "acked"; old.AckedAt = _clock.UtcNow.AddDays(-91);
            var fresh = _outbox.Add(); fresh.Status = "acked"; fresh.AckedAt = _clock.UtcNow.AddDays(-10);
            var rejected = _outbox.Add(); rejected.Status = "rejected";
            var pending = _outbox.Add(); pending.Next = _clock.UtcNow.AddHours(1); pending.E.Seq = 99;
            Engine().RunOnce();
            Assert.DoesNotContain(old, _outbox.Rows);
            Assert.Contains(fresh, _outbox.Rows);
            Assert.Contains(rejected, _outbox.Rows);
            Assert.Contains(pending, _outbox.Rows);
        }

        [Fact]
        public void Retry_pauses_grow_and_are_capped()
        {
            Assert.Equal(TimeSpan.FromSeconds(5), RetryPolicy.Delay(1, 0.5));
            Assert.Equal(TimeSpan.FromSeconds(10), RetryPolicy.Delay(2, 0.5));
            Assert.Equal(TimeSpan.FromSeconds(20), RetryPolicy.Delay(3, 0.5));
            Assert.Equal(TimeSpan.FromMinutes(10), RetryPolicy.Delay(30, 0.5));
            Assert.Equal(TimeSpan.FromSeconds(4), RetryPolicy.Delay(1, 0));
            Assert.True(RetryPolicy.Delay(50, 1) <= RetryPolicy.Max);
        }
    }
}
