using System;
using System.Linq;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Xunit;

namespace Notikikassa.Data.Tests
{
    public class DiscountDataTests
    {
        private class Clock : IClock { public DateTime UtcNow { get; set; } = DateTime.UtcNow; }

        [Fact]
        public void Discounted_sale_is_stored_listed_refunded_and_reported_correctly()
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
                var cid = cat.SaveCategory(owner, new Category { Name = "Мыши" }).Id;
                var mouse = cat.Save(owner, new CatalogItem { Name = "Мышь", CategoryId = cid, SalePrice = Money.FromTenge(5000), PurchasePrice = Money.FromTenge(3500) }).Id;
                var shifts = new ShiftRepository(t.Db);
                var sales = new SaleService(catalogRepo, new SaleRepository(t.Db), shifts, audit, clock);
                var shiftSvc = new ShiftService(shifts, audit, clock);
                var q = new SaleQueryRepository(t.Db);
                var refunds = new RefundService(new RefundRepository(t.Db), q, shifts, audit, clock);
                var query = new SaleQueryService(q);
                shiftSvc.Open(cashier, Money.Zero); shiftSvc.Open(owner, Money.Zero);

                var cart = new Cart(); var item = catalogRepo.GetById(mouse); cart.Add(item); cart.SetQuantity(item.Id, 3);
                cart.SetDiscountBasisPoints(1000); // 10 %
                var sale = sales.Complete(cashier, cart, PaymentMethod.KaspiTransfer);
                Assert.Equal(Money.FromTenge(13500), sale.Total);

                // история: скидка видна в сводке и в деталях
                var row = query.Search(owner, new SaleFilter()).Single();
                Assert.True(row.HasDiscount); Assert.Equal(1000, row.DiscountBasisPoints);
                Assert.Equal(Money.FromTenge(15000), row.Subtotal); Assert.Equal(Money.FromTenge(1500), row.Discount); Assert.Equal(Money.FromTenge(13500), row.Total);
                var d = query.GetDetails(owner, sale.Id);
                Assert.Equal(1000, d.Sale.DiscountBasisPoints); Assert.Equal(Money.FromTenge(1500), d.Sale.Discount);
                Assert.Equal(Money.FromTenge(13500), d.Lines[0].Item.LineTotal);   // оплачено по строке
                Assert.Equal(Money.FromTenge(5000), d.Lines[0].Item.UnitPrice);    // цена в каталоге на момент продажи

                // возврат: вернули ровно то, что заплатили
                var r1 = refunds.Refund(owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = d.Lines[0].Item.Id, Quantity = 1 } }, "брак");
                Assert.Equal(Money.FromTenge(4500), r1.Amount);
                var r2 = refunds.RefundFull(owner, sale.Id, "остаток");
                Assert.Equal(sale.Total, r1.Amount + r2.Amount);

                // аналитика: выручка после скидки, скидки отдельно, прибыль от фактически полученного
                var a = new AnalyticsService(new AnalyticsRepository(t.Db), users);
                var o = a.Overview(owner, DateRange.Today(DateTime.Now));
                Assert.Equal(Money.FromTenge(13500), o.Revenue);
                Assert.Equal(Money.FromTenge(1500), o.DiscountsTotal);
                Assert.Equal(1, o.DiscountedSalesCount);
                Assert.Equal(Money.Zero, o.NetRevenue);           // всё возвращено
                Assert.Equal(Money.Zero, o.Profit.Value);          // продажа 3 000 прибыли минус полный возврат = 0
            }
        }

        [Fact]
        public void Discount_above_99_99_percent_is_rejected_by_schema()
        {
            using (var t = new TempDb())
            {
                new MigrationRunner(t.Db).Migrate();
                using (var c = t.Db.Open())
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "INSERT INTO sales(sale_number,cashier_id,shift_id,subtotal_minor,total_minor,payment_method,status,created_at,completed_at,discount_percent_bp,discount_minor) VALUES('X',1,1,1,1,'cash','completed','t','t',10000,0)";
                    Assert.Throws<System.Data.SQLite.SQLiteException>(() => cmd.ExecuteNonQuery()); // CHECK: не больше 99,99 %
                }
            }
        }
    }
}
