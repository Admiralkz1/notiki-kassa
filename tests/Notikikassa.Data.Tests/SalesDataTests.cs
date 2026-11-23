using System;
using System.Data.SQLite;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Xunit;

namespace Notikikassa.Data.Tests
{
    public class SalesDataTests
    {
        private class Clock : IClock { public DateTime UtcNow { get; set; } = DateTime.UtcNow; }

        private class Env
        {
            public TempDb T = new TempDb(); public Clock Clock = new Clock();
            public User Owner; public long ItemId;
            public SaleService Sales; public ShiftService Shifts; public SaleRepository SaleRepo; public ShiftRepository ShiftRepo;
            public Env()
            {
                new MigrationRunner(T.Db).Migrate();
                var users = new UserRepository(T.Db); var audit = new AuditLogRepository(T.Db, Clock);
                Owner = new AuthService(users, audit, Clock, new LoginThrottle(Clock), 100).CreateOwner("O", "owner", "1234");
                var cat = new CatalogService(new CategoryRepository(T.Db), new CatalogRepository(T.Db), audit, Clock);
                var c = cat.SaveCategory(Owner, new Category { Name = "Мыши" });
                ItemId = cat.Save(Owner, new CatalogItem { Name = "Мышь", CategoryId = c.Id, SalePrice = Money.FromTenge(5000), PurchasePrice = Money.FromTenge(3500) }).Id;
                SaleRepo = new SaleRepository(T.Db); ShiftRepo = new ShiftRepository(T.Db);
                Sales = new SaleService(new CatalogRepository(T.Db), SaleRepo, ShiftRepo, audit, Clock);
                Shifts = new ShiftService(ShiftRepo, audit, Clock);
            }
            public Cart Cart(int qty) { var cart = new Cart(); var i = new CatalogRepository(T.Db).GetById(ItemId); cart.Add(i); cart.SetQuantity(i.Id, qty); return cart; }
            public long Count(string table) { using (var c = T.Db.Open()) using (var cmd = c.CreateCommand()) { cmd.CommandText = "SELECT COUNT(*) FROM " + table; return (long)cmd.ExecuteScalar(); } }
        }

        [Fact]
        public void Sale_is_saved_with_numbers_snapshots_and_cash_total()
        {
            var e = new Env();
            using (e.T)
            {
                e.Shifts.Open(e.Owner, Money.FromTenge(10000));
                var s1 = e.Sales.Complete(e.Owner, e.Cart(3), PaymentMethod.Cash);
                var s2 = e.Sales.Complete(e.Owner, e.Cart(1), PaymentMethod.KaspiTransfer);
                var local = e.Clock.UtcNow.ToLocalTime();
                Assert.Equal(SaleNumber.Format(local, 1), s1.SaleNumber);
                Assert.Equal(SaleNumber.Format(local, 2), s2.SaleNumber);
                Assert.NotEqual(0, s1.Items[0].Id); // id строк проставляются репозиторием
                Assert.NotEqual(s1.Items[0].Id, s2.Items[0].Id);
                Assert.Equal(2, e.Count("sales"));
                Assert.Equal(2, e.Count("sale_items"));
                var shift = e.Shifts.GetOpen(e.Owner);
                Assert.Equal(Money.FromTenge(25000), e.Shifts.Expected(shift));
                var closed = e.Shifts.Close(e.Owner, Money.FromTenge(25000));
                Assert.Equal(Money.Zero, closed.Difference);
                Assert.Null(e.Shifts.GetOpen(e.Owner));
            }
        }

        [Fact]
        public void Numbering_restarts_on_next_day()
        {
            var e = new Env();
            using (e.T)
            {
                e.Shifts.Open(e.Owner, Money.Zero);
                e.Sales.Complete(e.Owner, e.Cart(1), PaymentMethod.Cash);
                e.Clock.UtcNow = e.Clock.UtcNow.AddDays(1);
                var next = e.Sales.Complete(e.Owner, e.Cart(1), PaymentMethod.Cash);
                Assert.EndsWith("-0001", next.SaleNumber);
            }
        }

        [Fact]
        public void Failure_in_the_middle_leaves_no_partial_sale()
        {
            var e = new Env();
            using (e.T)
            {
                var shift = e.Shifts.Open(e.Owner, Money.Zero);
                var sale = new Sale { CashierId = e.Owner.Id, ShiftId = shift.Id, PaymentMethod = PaymentMethod.Cash, CreatedAt = e.Clock.UtcNow, CompletedAt = e.Clock.UtcNow,
                    Subtotal = Money.FromTenge(10000), Total = Money.FromTenge(10000) };
                sale.Items.Add(new SaleItem { CatalogItemId = e.ItemId, ItemNameSnapshot = "ok", Quantity = 1, UnitPrice = Money.FromTenge(5000) });
                sale.Items.Add(new SaleItem { CatalogItemId = 99999, ItemNameSnapshot = "нет такой позиции", Quantity = 1, UnitPrice = Money.FromTenge(5000) }); // нарушит FK
                Assert.Throws<SQLiteException>(() => e.SaleRepo.CreateCompleted(sale));
                Assert.Equal(0, e.Count("sales"));
                Assert.Equal(0, e.Count("sale_items"));
                Assert.Null(sale.SaleNumber);
            }
        }

        [Fact]
        public void Only_one_open_shift_per_cashier_and_quantity_check()
        {
            var e = new Env();
            using (e.T)
            {
                e.Shifts.Open(e.Owner, Money.Zero);
                // Репозиторий проверяет внутри транзакции, а уникальный индекс страхует запись в обход программы.
                Assert.Throws<ValidationException>(() => e.ShiftRepo.Insert(new Shift { CashierId = e.Owner.Id, OpeningAmount = Money.Zero, OpenedAt = DateTime.UtcNow }));
                using (var c = e.T.Db.Open())
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = $"INSERT INTO kassa_shifts(cashier_id,opening_amount_minor,opened_at,status) VALUES({e.Owner.Id},0,'2026-01-01T00:00:00.000Z','open')";
                    Assert.Throws<SQLiteException>(() => cmd.ExecuteNonQuery());
                }
                using (var c = e.T.Db.Open())
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "INSERT INTO sale_items(sale_id,catalog_item_id,item_name_snapshot,item_type_snapshot,quantity,unit_price_minor,line_total_minor) VALUES(1,1,'x','product',0,1,1)";
                    Assert.Throws<SQLiteException>(() => cmd.ExecuteNonQuery());
                }
            }
        }
    }
}
