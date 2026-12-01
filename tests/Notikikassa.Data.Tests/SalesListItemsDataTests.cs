using System;
using System.Linq;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Xunit;

namespace Notikikassa.Data.Tests
{
    public class SalesListItemsDataTests
    {
        private class Clock : IClock { public DateTime UtcNow { get; set; } = DateTime.UtcNow; }

        [Fact]
        public void Sales_list_names_what_was_sold_in_the_order_of_the_receipt_lines()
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
                var cid = cat.SaveCategory(owner, new Category { Name = "Аксессуары" }).Id;
                var phones = cat.Save(owner, new CatalogItem { Name = "Наушники", CategoryId = cid, SalePrice = Money.FromTenge(3000), PurchasePrice = Money.FromTenge(2000) }).Id;
                var mouse = cat.Save(owner, new CatalogItem { Name = "Мышь", CategoryId = cid, SalePrice = Money.FromTenge(5000), PurchasePrice = Money.FromTenge(3500) }).Id;
                var shifts = new ShiftRepository(t.Db);
                var sales = new SaleService(catalogRepo, new SaleRepository(t.Db), shifts, audit, clock);
                new ShiftService(shifts, audit, clock).Open(cashier, Money.Zero);

                var cart = new Cart();
                var a = catalogRepo.GetById(phones); cart.Add(a); cart.SetQuantity(a.Id, 2);
                var b = catalogRepo.GetById(mouse); cart.Add(b);
                sales.Complete(cashier, cart, PaymentMethod.Cash);

                var row = new SaleQueryService(new SaleQueryRepository(t.Db)).Search(owner, new SaleFilter()).Single();
                Assert.Equal("Наушники 2 шт, Мышь 1 шт", row.ItemsText);
            }
        }
    }
}
