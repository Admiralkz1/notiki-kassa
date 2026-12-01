using System;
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
        public void The_refund_event_carries_the_restock_flag_in_protocol_v2_and_older_events_keep_their_version()
        {
            using (var w = new World())
            {
                var sale = w.Sell(2);
                w.Refunds.Refund(w.Owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = sale.Items[0].Id, Quantity = 1, Restock = true } }, "исправен");

                var events = w.Outbox.TakeDue(DateTime.UtcNow.AddDays(1), 100);
                Assert.All(events, e => Assert.Equal(2, e.SchemaVersion));
                var refund = JObject.Parse(events.First(e => e.EventType == "refund.created").Payload);
                Assert.True((bool)refund["items"][0]["restock"]);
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
