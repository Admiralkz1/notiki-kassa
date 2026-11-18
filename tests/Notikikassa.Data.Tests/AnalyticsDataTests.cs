using System;
using System.Linq;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Xunit;

namespace Notikikassa.Data.Tests
{
    public class AnalyticsDataTests
    {
        private class Clock : IClock { public DateTime UtcNow { get; set; } = DateTime.UtcNow; }

        [Fact]
        public void Analytics_on_real_sqlite_matches_expected_totals()
        {
            using (var t = new TempDb())
            {
                new MigrationRunner(t.Db).Migrate();
                var clock = new Clock();
                var users = new UserRepository(t.Db); var audit = new AuditLogRepository(t.Db, clock);
                var owner = new AuthService(users, audit, clock, new LoginThrottle(clock), 100).CreateOwner("Владелец", "owner", "1234");
                var cashier = new UserService(users, audit, clock, 100).CreateCashier(owner, "Айдар", "aidar", "5678");
                var catalogRepo = new CatalogRepository(t.Db);
                var cat = new CatalogService(new CategoryRepository(t.Db), catalogRepo, audit, clock);
                var mice = cat.SaveCategory(owner, new Category { Name = "Мыши" }).Id;
                var cables = cat.SaveCategory(owner, new Category { Name = "Кабели" }).Id;
                var mouse = cat.Save(owner, new CatalogItem { Name = "Мышь", CategoryId = mice, SalePrice = Money.FromTenge(5000), PurchasePrice = Money.FromTenge(3500) }).Id;
                var cable = cat.Save(owner, new CatalogItem { Name = "Кабель", CategoryId = cables, SalePrice = Money.FromTenge(1000) }).Id;

                var shifts = new ShiftRepository(t.Db);
                var sales = new SaleService(catalogRepo, new SaleRepository(t.Db), shifts, audit, clock);
                var shiftSvc = new ShiftService(shifts, audit, clock);
                var q = new SaleQueryRepository(t.Db);
                var refunds = new RefundService(new RefundRepository(t.Db), q, shifts, audit, clock);
                shiftSvc.Open(cashier, Money.Zero); shiftSvc.Open(owner, Money.Zero);

                Sale Sell(long item, int qty, PaymentMethod m)
                {
                    var cart = new Cart(); var i = catalogRepo.GetById(item); cart.Add(i); cart.SetQuantity(i.Id, qty);
                    return sales.Complete(cashier, cart, m);
                }
                var s1 = Sell(mouse, 3, PaymentMethod.KaspiTransfer);   // 15 000, закупка 10 500
                Sell(cable, 5, PaymentMethod.Cash);            //  5 000, без закупки
                refunds.Refund(owner, s1.Id, new[] { new RefundLineRequest { SaleItemId = s1.Items[0].Id, Quantity = 1 } }, "брак");

                var analytics = new AnalyticsService(new AnalyticsRepository(t.Db), users);
                var today = DateRange.Today(DateTime.Now);

                var o = analytics.Overview(owner, today);
                Assert.Equal(Money.FromTenge(20000), o.Revenue);
                Assert.Equal(2, o.SalesCount);
                Assert.Equal(8, o.Units);
                Assert.Equal(Money.FromTenge(5000), o.RefundsAmount);
                Assert.Equal(Money.FromTenge(15000), o.NetRevenue);
                Assert.Equal(Money.FromTenge(10000), o.AverageCheck);
                // прибыль: мышь 3×1500 − возврат 1×1500 = 3000; кабель без закупки → частично
                Assert.Equal(Money.FromTenge(3000), o.Profit.Value);
                Assert.True(o.Profit.IsPartial);

                var rank = analytics.RankItems(owner, today);
                Assert.Equal("Кабель", rank[0].Name); // 5 шт. > 3 шт.
                Assert.Equal(1, rank.Single(r => r.ItemId == mouse).RefundedUnits);
                Assert.Null(rank.Single(r => r.ItemId == cable).Profit.Value);

                var catStats = analytics.Categories(owner, today);
                Assert.Equal("Мыши", catStats[0].Name);
                Assert.Equal(0.75m, catStats[0].Share);

                var cs = analytics.Cashiers(owner, today);
                Assert.Single(cs);
                Assert.Equal("Айдар", cs[0].Name);
                Assert.Equal(1, cs[0].RefundsCount);
                Assert.Equal(2, cs[0].Payments.Count);

                var hours = analytics.Series(owner, today, Metric.Units);
                Assert.Equal(24, hours.Count);
                Assert.Equal(8, hours.Sum(h => h.Value));

                // вчерашний период пуст
                Assert.Equal(0, analytics.Overview(owner, DateRange.Yesterday(DateTime.Now)).SalesCount);
                Assert.Throws<AccessDeniedException>(() => analytics.Overview(cashier, today));
            }
        }
    }
}
