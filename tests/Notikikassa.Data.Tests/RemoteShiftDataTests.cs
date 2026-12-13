using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Notikikassa.Core.Sync;
using Xunit;

namespace Notikikassa.Data.Tests
{
    /// <summary>Шаг 1.4b на реальной SQLite: запрос закрытия, удалённые смены, события, сверка после восстановления копии.</summary>
    public class RemoteShiftDataTests
    {
        private class Clock : IClock { public DateTime UtcNow { get; set; } = new DateTime(2026, 11, 26, 9, 0, 0, DateTimeKind.Utc); }

        private class Env : IDisposable
        {
            public TempDb T = new TempDb(); public Clock Clock = new Clock();
            public User Owner, Cashier; public long ItemId; public string ItemUid;
            public SaleService Sales; public ShiftService Shifts; public ShiftRepository ShiftRepo; public UserRepository Users;
            public readonly RemoteInitiator By = new RemoteInitiator { CrmUserPublicId = "01OWNER", Name = "Владелец", CommandUid = Guid.NewGuid().ToString() };

            public Env()
            {
                new MigrationRunner(T.Db).Migrate();
                Users = new UserRepository(T.Db); var audit = new AuditLogRepository(T.Db, Clock);
                ShiftRepo = new ShiftRepository(T.Db);
                var auth = new AuthService(Users, audit, Clock, new LoginThrottle(Clock), 100);
                Owner = auth.CreateOwner("Владелец", "owner", "1234");
                Cashier = new UserService(Users, audit, Clock, 100, ShiftRepo).CreateCashier(Owner, "Айдар", "aidar", "5678");
                var catalogRepo = new CatalogRepository(T.Db);
                var cat = new CatalogService(new CategoryRepository(T.Db), catalogRepo, audit, Clock);
                var c = cat.SaveCategory(Owner, new Category { Name = "Мыши" });
                var item = cat.Save(Owner, new CatalogItem { Name = "Мышь", Sku = "M185", CategoryId = c.Id, SalePrice = Money.FromTenge(5000) });
                ItemId = item.Id; ItemUid = item.Uid;
                Sales = new SaleService(catalogRepo, new SaleRepository(T.Db), ShiftRepo, audit, Clock);
                Shifts = new ShiftService(ShiftRepo, audit, Clock);
            }

            public Sale Sell(User u)
            {
                var cart = new Cart(); var i = new CatalogRepository(T.Db).GetById(ItemId); cart.Add(i);
                return Sales.Complete(u, cart, PaymentMethod.Cash);
            }

            public JObject Payload(string type, string entity)
            {
                using (var c = T.Db.Open()) using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "SELECT payload FROM sync_outbox WHERE event_type=@t AND entity_uid=@e";
                    cmd.Parameters.AddWithValue("@t", type); cmd.Parameters.AddWithValue("@e", entity);
                    var v = cmd.ExecuteScalar();
                    return v == null ? null : JObject.Parse((string)v);
                }
            }

            public long Count(string sql) { using (var c = T.Db.Open()) using (var cmd = c.CreateCommand()) { cmd.CommandText = sql; return Convert.ToInt64(cmd.ExecuteScalar()); } }
            public void Dispose() => T.Dispose();
        }

        [Fact]
        public void A_close_request_blocks_sales_and_cash_moves_until_cancelled()
        {
            using (var e = new Env())
            {
                var shift = e.Shifts.Open(e.Cashier, Money.FromTenge(1000));
                e.Sell(e.Cashier);
                var requestUid = e.Shifts.RequestClose(e.By, shift.Uid);
                Assert.NotNull(requestUid);
                Assert.True(e.ShiftRepo.GetByUid(shift.Uid).CloseRequested);
                Assert.Throws<ValidationException>(() => e.Sell(e.Cashier));
                Assert.Throws<ValidationException>(() => e.Shifts.CashIn(e.Cashier, Money.FromTenge(100), "размен"));
                Assert.Null(e.Shifts.RequestClose(e.By, shift.Uid));                    // повтор безопасен

                var requested = e.Payload("shift.close_requested", requestUid);
                Assert.Equal("remote", (string)requested["requested_via"]);
                Assert.Equal(e.By.CommandUid, (string)requested["command_uid"]);

                e.Shifts.CancelCloseRequest(e.By, shift.Uid);
                e.Sell(e.Cashier);
                Assert.Equal(1, e.Count("SELECT COUNT(*) FROM sync_outbox WHERE event_type='shift.close_request_cancelled'"));
                // Аудит удалённых действий: user_id пустой, инициатор — в details.
                Assert.Equal(0, e.Count("SELECT COUNT(*) FROM audit_log WHERE action LIKE '%_remote' AND (user_id IS NOT NULL OR details NOT LIKE '%01OWNER%')"));
            }
        }

        [Fact]
        public void Remote_open_and_forced_close_write_events_crm_accepts()
        {
            using (var e = new Env())
            {
                var shift = e.Shifts.OpenFor(e.By, e.Users.GetByUid(e.Cashier.Uid), Money.FromTenge(1000));
                var opened = e.Payload("shift.opened", shift.Uid);
                Assert.Equal("remote", (string)opened["opened_via"]);
                Assert.Equal(e.By.CommandUid, (string)opened["command_uid"]);
                Assert.Throws<CommandRejectedException>(() => e.Shifts.OpenFor(new RemoteInitiator { CommandUid = "other" }, e.Cashier, Money.Zero));

                e.Sell(e.Cashier);
                e.Shifts.ForceCloseUnverified(e.By, shift.Uid, "кассир ушёл");
                var closed = e.Payload("shift.closed", shift.Uid);
                Assert.Equal("forced_unverified", (string)closed["close_mode"]);
                Assert.Equal(JTokenType.Null, closed["actual_amount"].Type);
                Assert.Equal(JTokenType.Null, closed["difference"].Type);
                Assert.Equal(600000L, (long)closed["expected_amount"]);
                Assert.Equal("кассир ушёл", (string)closed["reason"]);

                var count = e.Shifts.RecordCount(e.Owner, shift.Uid, Money.FromTenge(5900));
                var counted = e.Payload("shift.count_recorded", count.Uid);
                Assert.Equal(590000L, (long)counted["actual_amount"]);
                Assert.Equal(-10000L, (long)counted["difference"]);
                Assert.Null(e.ShiftRepo.GetByUid(shift.Uid).ActualClosingAmount);  // закрытие не переписано
            }
        }

        [Fact]
        public void Local_close_keeps_the_old_event_format()
        {
            using (var e = new Env())
            {
                var shift = e.Shifts.Open(e.Cashier, Money.Zero);
                e.Shifts.Close(e.Cashier, Money.Zero);
                var closed = e.Payload("shift.closed", shift.Uid);
                Assert.Equal("counted_local", (string)closed["close_mode"]);
                Assert.Null(closed["reason"]);
                Assert.Null(closed["command_uid"]);
                Assert.Null(e.Payload("shift.opened", shift.Uid)["command_uid"]);
            }
        }

        private static ReconcileEvent Ev(long seq, string type, string entity, JObject payload, string at = "2026-11-26T10:00:00.000Z", int schemaVersion = 1) => new ReconcileEvent
        {
            EventUid = Guid.NewGuid().ToString(), Seq = seq, Type = type, SchemaVersion = schemaVersion, EntityUid = entity, OccurredAt = DateTime.Parse(at).ToUniversalTime(),
            PayloadJson = payload.ToString(Newtonsoft.Json.Formatting.None), PayloadSha256 = "orig", Status = "accepted"
        };

        [Fact]
        public void Reconciliation_restores_accepted_records_as_facts_and_continues_numbering()
        {
            using (var e = new Env())
            {
                var shiftUid = Identity.NewUid(); var saleUid = Identity.NewUid(); var lineUid = Identity.NewUid();
                var number = SaleNumber.Format(new DateTime(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc).ToLocalTime(), 1, "");
                var events = new List<ReconcileEvent>
                {
                    Ev(1, "shift.opened", shiftUid, new JObject { ["shift_uid"] = shiftUid, ["cashier_uid"] = e.Cashier.Uid, ["opening_amount"] = 100000, ["opened_at"] = "2026-11-26T09:30:00.000Z", ["opened_via"] = "local" }),
                    Ev(2, "sale.completed", saleUid, new JObject
                    {
                        ["sale_uid"] = saleUid, ["sale_number"] = number, ["shift_uid"] = shiftUid, ["cashier_uid"] = e.Cashier.Uid,
                        ["subtotal"] = 500000, ["discount_bp"] = 0, ["discount"] = 0, ["total"] = 500000, ["payment_method"] = "cash", ["completed_at"] = "2026-11-26T10:00:00.000Z",
                        ["items"] = new JArray { new JObject { ["item_uid"] = lineUid, ["catalog_item_uid"] = e.ItemUid, ["name"] = "Мышь (старая цена)", ["type"] = "product",
                            ["sku"] = "M185", ["quantity"] = 1, ["unit_price"] = 500000, ["unit_cost"] = null, ["line_total"] = 500000 } }
                    })
                };
                var store = new ReconcileApplier(e.T.Db);
                Assert.Empty(store.ApplyPage(events, new List<long[]>()));
                Assert.Empty(store.ApplyPage(events, new List<long[]>()));             // повтор ничего не дублирует
                store.Complete(2, new List<long[]>());

                Assert.Equal(1, e.Count("SELECT COUNT(*) FROM sales"));
                Assert.Equal(1, e.Count("SELECT COUNT(*) FROM sale_items WHERE item_name_snapshot='Мышь (старая цена)'"));
                Assert.Equal(2, e.Count("SELECT COUNT(*) FROM sync_outbox WHERE status='acked' AND payload_sha256='orig'"));
                Assert.Equal(2, new OutboxRepository(e.T.Db).LocalMaxSeq());
                // Смена открыта, как в CRM; следующая продажа получает следующий номер и номер события.
                var next = e.Sell(e.Cashier);
                Assert.EndsWith("0002", next.SaleNumber);
                Assert.Equal(3, e.Count("SELECT MAX(seq) FROM sync_outbox"));
                Assert.Equal(1, e.Count("SELECT COUNT(*) FROM audit_log WHERE action='restored_from_crm'"));
            }
        }

        [Fact]
        public void Reconciliation_restores_a_restocked_refund_as_a_physical_return_and_is_idempotent()
        {
            using (var e = new Env())
            {
                var shiftUid = Identity.NewUid();
                var saleUid = Identity.NewUid();
                var saleItemUid = Identity.NewUid();
                var refundUid = Identity.NewUid();
                var refundItemUid = Identity.NewUid();
                var number = SaleNumber.Format(new DateTime(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc).ToLocalTime(), 1, "");
                var events = new List<ReconcileEvent>
                {
                    Ev(1, "shift.opened", shiftUid, new JObject { ["shift_uid"] = shiftUid, ["cashier_uid"] = e.Cashier.Uid, ["opening_amount"] = 0, ["opened_at"] = "2026-11-26T09:30:00.000Z", ["opened_via"] = "local" }),
                    Ev(2, "sale.completed", saleUid, new JObject
                    {
                        ["sale_uid"] = saleUid, ["sale_number"] = number, ["shift_uid"] = shiftUid, ["cashier_uid"] = e.Cashier.Uid,
                        ["subtotal"] = 500000, ["discount_bp"] = 0, ["discount"] = 0, ["total"] = 500000, ["payment_method"] = "cash", ["completed_at"] = "2026-11-26T10:00:00.000Z",
                        ["items"] = new JArray { new JObject { ["item_uid"] = saleItemUid, ["catalog_item_uid"] = e.ItemUid, ["name"] = "Мышь", ["type"] = "product",
                            ["sku"] = "M185", ["quantity"] = 1, ["unit_price"] = 500000, ["unit_cost"] = null, ["line_total"] = 500000 } }
                    }),
                    Ev(3, "refund.created", refundUid, new JObject
                    {
                        ["refund_uid"] = refundUid, ["original_sale_uid"] = saleUid, ["user_uid"] = e.Owner.Uid, ["shift_uid"] = null,
                        ["reason"] = "товар получен вместе с возвратом", ["amount"] = 500000, ["payment_method"] = "cash",
                        ["items"] = new JArray { new JObject { ["item_uid"] = refundItemUid, ["sale_item_uid"] = saleItemUid, ["quantity"] = 1, ["amount"] = 500000, ["restock"] = true } }
                    })
                };

                var store = new ReconcileApplier(e.T.Db);
                Assert.Empty(store.ApplyPage(events, new List<long[]>()) );
                Assert.Equal(1, e.Count("SELECT COUNT(*) FROM physical_returns"));
                Assert.Equal(1, e.Count("SELECT COUNT(*) FROM physical_returns pr JOIN refund_items ri ON ri.id=pr.refund_item_id WHERE ri.restock=1"));

                // Повтор той же страницы не создаёт второй факт физической приёмки.
                Assert.Empty(store.ApplyPage(events, new List<long[]>()) );
                Assert.Equal(1, e.Count("SELECT COUNT(*) FROM physical_returns"));
            }
        }

        [Fact]
        public void Reconciliation_restores_serial_identity_so_physical_receipt_can_be_sent_once()
        {
            using (var e = new Env())
            {
                var shiftUid = Identity.NewUid();
                var saleUid = Identity.NewUid();
                var saleItemUid = Identity.NewUid();
                var instanceUid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
                var inventoryCode = "QR-SERIAL-RESTORED";
                var serialNumber = "SN-RESTORE-0001";
                var assignmentUid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
                var capabilityProof = new string('c', 64);
                var number = SaleNumber.Format(new DateTime(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc).ToLocalTime(), 1, "");
                var sale = Ev(2, "sale.completed", saleUid, new JObject
                {
                    ["sale_uid"] = saleUid, ["sale_number"] = number, ["shift_uid"] = shiftUid, ["cashier_uid"] = e.Cashier.Uid,
                    ["subtotal"] = 500000, ["discount_bp"] = 0, ["discount"] = 0, ["total"] = 500000, ["payment_method"] = "cash", ["completed_at"] = "2026-11-26T10:00:00.000Z",
                    ["items"] = new JArray { new JObject
                    {
                        ["item_uid"] = saleItemUid, ["catalog_item_uid"] = e.ItemUid, ["name"] = "Серийная мышь", ["type"] = "product",
                        ["sku"] = "M185-SN", ["quantity"] = 1, ["unit_price"] = 500000, ["unit_cost"] = 350000, ["line_total"] = 500000,
                        ["instance_uid"] = instanceUid, ["inventory_code"] = inventoryCode, ["serial_number"] = serialNumber,
                        ["assignment_uid"] = assignmentUid, ["assignment_generation"] = 7, ["capability_proof"] = capabilityProof
                    } }
                }, schemaVersion: 3);
                var store = new ReconcileApplier(e.T.Db);
                var restore = new List<ReconcileEvent>
                {
                    Ev(1, "shift.opened", shiftUid, new JObject
                    {
                        ["shift_uid"] = shiftUid, ["cashier_uid"] = e.Cashier.Uid, ["opening_amount"] = 0,
                        ["opened_at"] = "2026-11-26T09:30:00.000Z", ["opened_via"] = "local"
                    }),
                    sale
                };
                Assert.Empty(store.ApplyPage(restore, new List<long[]>()));
                // Finish the restore checkpoint before allowing new local operations. This
                // advances the outbox sequence beyond the restored sale (seq 2).
                store.Complete(2, new List<long[]>());

                var saleId = e.Count("SELECT id FROM sales WHERE uid='" + saleUid + "'");
                var restoredLine = new SaleQueryRepository(e.T.Db).GetDetails(saleId).Lines.Single().Item;
                Assert.Equal(instanceUid, restoredLine.InstanceUid);
                Assert.Equal(inventoryCode, restoredLine.InventoryCode);
                Assert.Equal(serialNumber, restoredLine.SerialNumber);
                using (var c = e.T.Db.Open())
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "SELECT assignment_uid,assignment_generation,capability_proof FROM sale_items WHERE uid=@uid";
                    cmd.Parameters.AddWithValue("@uid", saleItemUid);
                    using (var reader = cmd.ExecuteReader())
                    {
                        Assert.True(reader.Read());
                        Assert.Equal(assignmentUid, reader.GetString(0));
                        Assert.Equal(7, reader.GetInt32(1));
                        Assert.Equal(capabilityProof, reader.GetString(2));
                    }
                }

                var shift = e.ShiftRepo.GetByUid(shiftUid);
                var refunds = new RefundRepository(e.T.Db);
                var financialRefund = new Refund
                {
                    OriginalSaleId = saleId, UserId = e.Cashier.Id, ShiftId = shift.Id, Reason = "Деньги возвращены",
                    Amount = new Money(500000), PaymentMethod = PaymentMethod.Cash, CreatedAt = e.Clock.UtcNow
                };
                financialRefund.Items.Add(new RefundItem { SaleItemId = restoredLine.Id, Quantity = 1, Amount = new Money(500000) });
                refunds.Create(financialRefund);

                var physical = refunds.ReceivePhysical(restoredLine.Id, e.Cashier.Id, "Экземпляр физически получен", e.Clock.UtcNow);
                var afterReceipt = new SaleQueryRepository(e.T.Db).GetDetails(saleId).Lines.Single();
                Assert.Equal(instanceUid, afterReceipt.Item.InstanceUid);
                Assert.True(afterReceipt.PhysicalReturned);
                Assert.False(afterReceipt.CanReceivePhysical);

                var physicalEvent = new OutboxRepository(e.T.Db).TakeDue(DateTime.UtcNow.AddDays(1), 100)
                    .Single(x => x.EventType == "refund.physical_received");
                var payload = JObject.Parse(physicalEvent.Payload);
                Assert.Equal(physical.Uid, (string)payload["return_uid"]);
                Assert.Equal(instanceUid, (string)payload["instance_uid"]);

                // CRM's already accepted event comes back during restore reconciliation. Its
                // sequence and event uid match the local outbox row, so no second receipt is made.
                var replay = new ReconcileEvent
                {
                    EventUid = physicalEvent.EventUid, Seq = physicalEvent.Seq, Type = physicalEvent.EventType,
                    SchemaVersion = physicalEvent.SchemaVersion, EntityUid = physicalEvent.EntityUid, UserUid = physicalEvent.UserUid,
                    OccurredAt = physicalEvent.OccurredAt, PayloadJson = physicalEvent.Payload, PayloadSha256 = physicalEvent.PayloadSha256,
                    Status = "accepted"
                };
                Assert.Empty(store.ApplyPage(new List<ReconcileEvent> { replay }, new List<long[]>()));
                Assert.Equal(1, e.Count("SELECT COUNT(*) FROM physical_returns"));
                Assert.True(new SaleQueryRepository(e.T.Db).GetDetails(saleId).Lines.Single().PhysicalReturned);
            }
        }

        [Fact]
        public void An_event_depending_on_a_lost_one_is_skipped_only_when_there_is_a_gap_before_it()
        {
            using (var e = new Env())
            {
                var refundUid = Identity.NewUid();
                var refund = Ev(5, "refund.created", refundUid, new JObject
                {
                    ["refund_uid"] = refundUid, ["original_sale_uid"] = Identity.NewUid(), ["user_uid"] = e.Owner.Uid, ["shift_uid"] = null, ["reason"] = "брак",
                    ["amount"] = 100, ["payment_method"] = "card", ["items"] = new JArray { new JObject { ["item_uid"] = Identity.NewUid(), ["sale_item_uid"] = Identity.NewUid(), ["quantity"] = 1, ["amount"] = 100 } }
                });
                var store = new ReconcileApplier(e.T.Db);
                Assert.Throws<ValidationException>(() => store.ApplyPage(new List<ReconcileEvent> { refund }, new List<long[]>()));
                Assert.Equal(new long[] { 5 }, store.ApplyPage(new List<ReconcileEvent> { refund }, new List<long[]> { new long[] { 3, 4 } }));
                Assert.Equal(0, e.Count("SELECT COUNT(*) FROM refunds"));
            }
        }

        [Fact]
        public void A_number_taken_by_another_local_event_stops_reconciliation()
        {
            using (var e = new Env())
            {
                e.Shifts.Open(e.Cashier, Money.Zero);                                   // локальное событие № 1
                var uid = Identity.NewUid();
                var other = Ev(1, "shift.opened", uid, new JObject { ["shift_uid"] = uid, ["cashier_uid"] = e.Owner.Uid, ["opening_amount"] = 0, ["opened_at"] = "2026-11-26T09:00:00.000Z", ["opened_via"] = "local" });
                Assert.Throws<ValidationException>(() => new ReconcileApplier(e.T.Db).ApplyPage(new List<ReconcileEvent> { other }, new List<long[]>()));
                Assert.Equal(1, e.Count("SELECT COUNT(*) FROM kassa_shifts"));
            }
        }
    }
}
