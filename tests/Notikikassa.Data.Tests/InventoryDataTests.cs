using System;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Notikikassa.Core.Sync;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Notikikassa.Data.Tests
{
    public class InventoryDataTests
    {
        private class Clock : IClock { public DateTime UtcNow { get; set; } = DateTime.UtcNow; }

        private class World : IDisposable
        {
            public TempDb T = new TempDb(); public Clock Clock = new Clock();
            public User Owner, Cashier; public long MouseId; public string MouseUid;
            public SaleService Sales; public RefundService Refunds; public SaleQueryService Query; public CatalogRepository CatalogRepo;
            public OutboxRepository Outbox;

            public World()
            {
                new MigrationRunner(T.Db).Migrate();
                var users = new UserRepository(T.Db); var audit = new AuditLogRepository(T.Db, Clock);
                Owner = new AuthService(users, audit, Clock, new LoginThrottle(Clock), 100).CreateOwner("Владелец", "owner", "1234");
                Cashier = new UserService(users, audit, Clock, 100).CreateCashier(Owner, "Айдар", "aidar", "5678");
                CatalogRepo = new CatalogRepository(T.Db);
                var cat = new CatalogService(new CategoryRepository(T.Db), CatalogRepo, audit, Clock);
                var cid = cat.SaveCategory(Owner, new Category { Name = "Мыши" }).Id;
                MouseId = cat.Save(Owner, new CatalogItem { Name = "Мышь", CategoryId = cid, SalePrice = Money.FromTenge(5000), PurchasePrice = Money.FromTenge(3500) }).Id;
                MouseUid = CatalogRepo.GetById(MouseId).Uid;
                var shifts = new ShiftRepository(T.Db);
                Sales = new SaleService(CatalogRepo, new SaleRepository(T.Db), shifts, audit, Clock);
                var q = new SaleQueryRepository(T.Db);
                Query = new SaleQueryService(q);
                Refunds = new RefundService(new RefundRepository(T.Db), q, shifts, audit, Clock);
                Outbox = new OutboxRepository(T.Db);
                new ShiftService(shifts, audit, Clock).Open(Cashier, Money.Zero);
            }

            public Sale Sell(int qty)
            {
                var cart = new Cart(); var item = CatalogRepo.GetById(MouseId); cart.Add(item); cart.SetQuantity(item.Id, qty);
                return Sales.Complete(Cashier, cart, PaymentMethod.Cash);
            }

            public void Snapshot(int onHand, long throughSeq, bool known = true, int? threshold = null)
            {
                var item = new ChangeItem { Type = "inventory_snapshot", ItemUid = MouseUid, Unit = "шт", InventoryManaged = true, StockKnown = known, OnHand = onHand, LowStockThreshold = threshold, ThroughEventSeq = throughSeq };
                new ChangeFeedStore(T.Db).ApplyPage(new[] { item }, 1);
            }

            public StockInfo Stock() => new StockQuery(T.Db).Get(new[] { MouseId })[MouseId];
            public long SaleSeq() => Outbox.TakeDue(DateTime.UtcNow.AddDays(1), 100).First(e => e.EventType == "sale.completed").Seq;
            public void Dispose() => T.Dispose();
        }

        [Fact]
        public void A_sale_after_the_snapshot_lowers_the_shown_stock_at_once_and_is_not_subtracted_twice_when_a_snapshot_with_it_arrives()
        {
            using (var w = new World())
            {
                w.Snapshot(10, throughSeq: 0);
                Assert.Equal(10, w.Stock().OnHand);

                w.Sell(3);
                Assert.Equal(7, w.Stock().OnHand);   // сразу после продажи, без связи с CRM

                // CRM учла продажу: в новом снимке уже 7, и событие входит в through_seq — повторно не вычитается.
                w.Snapshot(7, throughSeq: w.SaleSeq());
                Assert.Equal(7, w.Stock().OnHand);

                // Продажа после этого снимка снова вычитается.
                w.Sell(2);
                Assert.Equal(5, w.Stock().OnHand);
            }
        }

        [Fact]
        public void A_restocked_refund_adds_the_goods_back_and_a_plain_refund_does_not()
        {
            using (var w = new World())
            {
                w.Snapshot(10, throughSeq: 0);
                var sale = w.Sell(4);
                Assert.Equal(6, w.Stock().OnHand);

                var line = sale.Items[0];
                w.Refunds.Refund(w.Owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = line.Id, Quantity = 1 } }, "брак");
                Assert.Equal(6, w.Stock().OnHand);   // деньги вернули, товар нет

                w.Refunds.Refund(w.Owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = line.Id, Quantity = 2, Restock = true } }, "исправен");
                Assert.Equal(8, w.Stock().OnHand);
            }
        }

        [Fact]
        public void A_serial_physical_return_is_separate_from_money_and_idempotent()
        {
            using (var w = new World())
            {
                var sale = w.Sell(1);
                var line = sale.Items[0];
                using (var c = w.T.Db.Open())
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "UPDATE sale_items SET instance_uid=@uid,inventory_code=@code,serial_number=@serial WHERE id=@id";
                    cmd.Parameters.AddWithValue("@uid", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
                    cmd.Parameters.AddWithValue("@code", "QR-SERIAL-1");
                    cmd.Parameters.AddWithValue("@serial", "SN-1");
                    cmd.Parameters.AddWithValue("@id", line.Id);
                    cmd.ExecuteNonQuery();
                }
                w.Refunds.Refund(w.Owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = line.Id, Quantity = 1 } }, "деньги отдельно");

                var physical = w.Refunds.ReceivePhysical(w.Owner, line.Id, "товар получен позже");
                var repeated = w.Refunds.ReceivePhysical(w.Owner, line.Id, "повторная кнопка");
                Assert.Equal(physical.Id, repeated.Id);
                Assert.True(w.Query.GetDetails(w.Owner, sale.Id).Lines[0].PhysicalReturned);
                var events = w.Outbox.TakeDue(DateTime.UtcNow.AddDays(1), 100);
                Assert.Single(events, e => e.EventType == "refund.physical_received");
                var payload = Newtonsoft.Json.Linq.JObject.Parse(events.Single(e => e.EventType == "refund.physical_received").Payload);
                Assert.Equal(physical.Uid, (string)payload["return_uid"]);
                Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", (string)payload["instance_uid"]);
            }
        }

        [Fact]
        public void The_refund_event_carries_the_restock_flag_in_protocol_v3()
        {
            using (var w = new World())
            {
                var sale = w.Sell(2);
                w.Refunds.Refund(w.Owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = sale.Items[0].Id, Quantity = 1, Restock = true } }, "исправен");

                var events = w.Outbox.TakeDue(DateTime.UtcNow.AddDays(1), 100);
                Assert.All(events, e => Assert.Equal(3, e.SchemaVersion));
                var refund = JObject.Parse(events.First(e => e.EventType == "refund.created").Payload);
                Assert.True((bool)refund["items"][0]["restock"]);
            }
        }

        [Fact]
        public void Physical_return_contract_fixture_matches_the_crm_v3_shape()
        {
            var contract = JObject.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "physical-return-v1.json")));
            Assert.Equal("refund.physical_received", (string)contract["type"]);
            Assert.Equal(3, (int)contract["schema_version"]);
            var payload = (JObject)contract["payload"];
            Assert.Equal((string)contract["entity_uid"], (string)payload["return_uid"]);
            Assert.Equal(new[] { "return_uid", "refund_uid", "original_sale_uid", "user_uid", "sale_item_uid", "refund_item_uid", "instance_uid", "reason", "received_at" },
                payload.Properties().Select(p => p.Name).ToArray());
        }

        [Fact]
        public void Generated_physical_return_event_has_the_shared_contract_shape()
        {
            using (var w = new World())
            {
                var sale = w.Sell(1);
                var line = sale.Items[0];
                using (var c = w.T.Db.Open())
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "UPDATE sale_items SET instance_uid=@uid,inventory_code=@code,serial_number=@serial WHERE id=@id";
                    cmd.Parameters.AddWithValue("@uid", "11111111111111111111111111111111");
                    cmd.Parameters.AddWithValue("@code", "QR-CONTRACT-1");
                    cmd.Parameters.AddWithValue("@serial", "SN-CONTRACT-1");
                    cmd.Parameters.AddWithValue("@id", line.Id);
                    cmd.ExecuteNonQuery();
                }
                w.Refunds.Refund(w.Owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = line.Id, Quantity = 1 } }, "деньги отдельно");
                w.Refunds.ReceivePhysical(w.Owner, line.Id, "товар принят позже");

                var generated = w.Outbox.TakeDue(DateTime.UtcNow.AddDays(1), 100).Single(e => e.EventType == "refund.physical_received");
                var fixture = JObject.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "physical-return-v1.json")));
                var payload = JObject.Parse(generated.Payload);
                Assert.Equal((string)fixture["type"], generated.EventType);
                Assert.Equal((int)fixture["schema_version"], generated.SchemaVersion);
                Assert.Equal(((JObject)fixture["payload"]).Properties().Select(p => p.Name).OrderBy(name => name).ToArray(), payload.Properties().Select(p => p.Name).OrderBy(name => name).ToArray());
                Assert.Matches("^[0-9a-f]{32}$", (string)payload["return_uid"]);
                Assert.Equal("11111111111111111111111111111111", (string)payload["instance_uid"]);
            }
        }

        [Fact]
        public void Unknown_stock_is_not_shown_and_an_unstocked_good_has_no_info()
        {
            using (var w = new World())
            {
                w.Snapshot(0, throughSeq: 0, known: false);
                Assert.False(w.Stock().Show);        // учёт филиала не запущен: молчим, а не показываем ноль

                var other = new StockQuery(w.T.Db).Get(new long[] { 99999 });
                Assert.Empty(other);
            }
        }

        [Fact]
        public void An_older_snapshot_does_not_roll_the_stock_back()
        {
            using (var w = new World())
            {
                w.Snapshot(5, throughSeq: 10);
                w.Snapshot(9, throughSeq: 4);        // повтор старой страницы ленты
                Assert.Equal(5, w.Stock().OnHand);
            }
        }
    }
}
