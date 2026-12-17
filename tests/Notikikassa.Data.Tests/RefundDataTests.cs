using System;
using System.Data.SQLite;
using System.Linq;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Xunit;

namespace Notikikassa.Data.Tests
{
    public class RefundDataTests
    {
        private class Clock : IClock { public DateTime UtcNow { get; set; } = DateTime.UtcNow; }

        private class Env : IDisposable
        {
            public TempDb T = new TempDb(); public Clock Clock = new Clock();
            public User Owner, Cashier; public long MouseId, CableId, CategoryId;
            public SaleService Sales; public ShiftService Shifts; public RefundService Refunds; public SaleQueryService Query;

            public Env()
            {
                new MigrationRunner(T.Db).Migrate();
                var users = new UserRepository(T.Db); var audit = new AuditLogRepository(T.Db, Clock);
                Owner = new AuthService(users, audit, Clock, new LoginThrottle(Clock), 100).CreateOwner("Владелец", "owner", "1234");
                Cashier = new UserService(users, audit, Clock, 100).CreateCashier(Owner, "Айдар", "aidar", "5678");
                var catalogRepo = new CatalogRepository(T.Db);
                var cat = new CatalogService(new CategoryRepository(T.Db), catalogRepo, audit, Clock);
                CategoryId = cat.SaveCategory(Owner, new Category { Name = "Мыши" }).Id;
                var other = cat.SaveCategory(Owner, new Category { Name = "Кабели" }).Id;
                MouseId = cat.Save(Owner, new CatalogItem { Name = "Мышь", CategoryId = CategoryId, SalePrice = Money.FromTenge(5000) }).Id;
                CableId = cat.Save(Owner, new CatalogItem { Name = "Кабель", CategoryId = other, SalePrice = Money.FromTenge(1000) }).Id;
                var shiftRepo = new ShiftRepository(T.Db);
                Sales = new SaleService(catalogRepo, new SaleRepository(T.Db), shiftRepo, audit, Clock);
                Shifts = new ShiftService(shiftRepo, audit, Clock);
                var q = new SaleQueryRepository(T.Db);
                Refunds = new RefundService(new RefundRepository(T.Db), q, shiftRepo, audit, Clock);
                Query = new SaleQueryService(q);
            }

            public Sale Sell(User u, long itemId, int qty, PaymentMethod m)
            {
                var cart = new Cart(); var i = new CatalogRepository(T.Db).GetById(itemId); cart.Add(i); cart.SetQuantity(i.Id, qty);
                return Sales.Complete(u, cart, m);
            }

            public long Count(string table) { using (var c = T.Db.Open()) using (var cmd = c.CreateCommand()) { cmd.CommandText = "SELECT COUNT(*) FROM " + table; return (long)cmd.ExecuteScalar(); } }
            public void Dispose() => T.Dispose();
        }

        [Fact]
        public void Partial_and_full_refund_update_status_and_totals()
        {
            using (var e = new Env())
            {
                e.Shifts.Open(e.Cashier, Money.Zero);
                var sale = e.Sell(e.Cashier, e.MouseId, 3, PaymentMethod.KaspiTransfer);
                var itemId = sale.Items[0].Id;
                e.Refunds.Refund(e.Owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = itemId, Quantity = 1 } }, "брак");
                var d = e.Query.GetDetails(e.Owner, sale.Id);
                Assert.Equal(RefundStatus.Partial, d.Status);
                Assert.Equal(1, d.Lines[0].RefundedQuantity);
                Assert.Equal(2, d.Lines[0].RemainingQuantity);
                Assert.Equal("Айдар", d.CashierName);
                Assert.Single(d.Refunds);
                var methods = e.Shifts.Payments(e.Owner, sale.ShiftId);
                var transfer = methods.Single(p => p.Method == PaymentMethod.KaspiTransfer);
                Assert.Equal(Money.FromTenge(15000), transfer.Sales);
                Assert.Equal(Money.FromTenge(5000), transfer.Refunds);
                Assert.Equal(Money.FromTenge(10000), transfer.Net);
                Assert.Equal(Money.Zero, methods.Single(p => p.Method == PaymentMethod.Qr).Net);
                Assert.DoesNotContain(e.Shifts.Payments(e.Cashier, sale.ShiftId), p => p.Method == PaymentMethod.Cash);
                Assert.Throws<AccessDeniedException>(() => e.Shifts.Payments(e.Cashier, sale.ShiftId + 1));

                e.Refunds.RefundFull(e.Owner, sale.Id, "остаток");
                Assert.Equal(RefundStatus.Full, e.Query.GetDetails(e.Owner, sale.Id).Status);
                Assert.Equal(Money.FromTenge(15000), e.Query.Search(e.Owner, new SaleFilter())[0].RefundedTotal);
            }
        }

        [Fact]
        public void Over_limit_refund_is_rejected_and_leaves_no_rows()
        {
            using (var e = new Env())
            {
                e.Shifts.Open(e.Cashier, Money.Zero);
                var sale = e.Sell(e.Cashier, e.MouseId, 2, PaymentMethod.KaspiTransfer);
                var id = sale.Items[0].Id;
                e.Refunds.Refund(e.Owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = id, Quantity = 2 } }, "всё");
                Assert.Throws<ValidationException>(() =>
                    e.Refunds.Refund(e.Owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = id, Quantity = 1 } }, "лишнее"));
                Assert.Equal(1, e.Count("refunds"));
                Assert.Equal(1, e.Count("refund_items"));

                // Защита на уровне репозитория (минуя сервис): откат целиком, строка refunds не остаётся.
                var repo = new RefundRepository(e.T.Db);
                var raw = new Refund { OriginalSaleId = sale.Id, UserId = e.Owner.Id, Reason = "обход сервиса", PaymentMethod = PaymentMethod.KaspiTransfer,
                    CreatedAt = e.Clock.UtcNow, Amount = Money.FromTenge(5000) };
                raw.Items.Add(new RefundItem { SaleItemId = id, Quantity = 1, Amount = Money.FromTenge(5000) });
                Assert.Throws<ValidationException>(() => repo.Create(raw));
                Assert.Equal(1, e.Count("refunds"));
                Assert.Equal(0, raw.Id);
            }
        }

        [Fact]
        public void Cash_refund_and_movements_change_expected_cash_per_shift()
        {
            using (var e = new Env())
            {
                var sc = e.Shifts.Open(e.Cashier, Money.FromTenge(10000));
                Assert.Throws<ValidationException>(() => e.Shifts.Open(e.Owner, Money.FromTenge(1000))); // одна касса — одна смена
                var sale = e.Sell(e.Cashier, e.MouseId, 3, PaymentMethod.Cash);
                e.Sell(e.Cashier, e.MouseId, 2, PaymentMethod.KaspiTransfer);
                e.Shifts.CashIn(e.Cashier, Money.FromTenge(2000), "размен");
                e.Shifts.CashOut(e.Cashier, Money.FromTenge(500), "инкассация");
                Assert.Equal(Money.FromTenge(26500), e.Shifts.Expected(sc));
                Assert.Equal(2, e.Shifts.Movements(e.Cashier, sc.Id).Count);

                // Владелец возвращает наличные в текущей смене кассы (кассира), исполнитель — владелец (Р20).
                var r = e.Refunds.Refund(e.Owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = sale.Items[0].Id, Quantity = 1 } }, "брак");
                Assert.Equal(sc.Id, r.ShiftId);
                Assert.Equal(Money.FromTenge(21500), e.Shifts.Expected(sc));
                Assert.Throws<ValidationException>(() => e.Shifts.CashOut(e.Cashier, Money.FromTenge(21501), "много"));
                var m = e.Shifts.CashOut(e.Owner, Money.FromTenge(1500), "инкассация");
                Assert.Equal(sc.Id, m.ShiftId);
                Assert.Equal(Money.FromTenge(20000), e.Shifts.Expected(sc));
                Assert.Single(e.Shifts.ListAll(e.Owner));
            }
        }

        [Fact]
        public void History_filters_by_period_cashier_item_and_category_with_access_rules()
        {
            using (var e = new Env())
            {
                e.Shifts.Open(e.Cashier, Money.Zero);
                e.Sell(e.Cashier, e.MouseId, 1, PaymentMethod.Cash);
                e.Shifts.Close(e.Cashier, Money.FromTenge(5000)); // смены — последовательно
                e.Shifts.Open(e.Owner, Money.Zero);
                e.Sell(e.Owner, e.CableId, 2, PaymentMethod.KaspiTransfer);
                var now = e.Clock.UtcNow.ToLocalTime();

                Assert.Equal(2, e.Query.Search(e.Owner, new SaleFilter { Range = DateRange.Today(now) }).Count);
                Assert.Empty(e.Query.Search(e.Owner, new SaleFilter { Range = DateRange.Yesterday(now) }));
                Assert.Single(e.Query.Search(e.Owner, new SaleFilter { CashierId = e.Cashier.Id }));
                Assert.Single(e.Query.Search(e.Owner, new SaleFilter { CatalogItemId = e.CableId }));
                Assert.Single(e.Query.Search(e.Owner, new SaleFilter { CategoryId = e.CategoryId }));
                Assert.Equal(2, e.Query.Search(e.Owner, new SaleFilter()).Count);
                var cable = e.Query.Search(e.Owner, new SaleFilter { CatalogItemId = e.CableId })[0];
                Assert.Equal(1, cable.ItemCount);
                Assert.Equal(2, cable.UnitCount); // 2 шт. в одной строке

                // Кассир не может запросить чужие продажи, даже подставив чужой id.
                var mine = e.Query.Search(e.Cashier, new SaleFilter { CashierId = e.Owner.Id });
                Assert.Single(mine);
                Assert.Equal(e.Cashier.Id, mine[0].CashierId);
                var foreign = e.Query.Search(e.Owner, new SaleFilter { CashierId = e.Owner.Id })[0];
                Assert.Throws<ValidationException>(() => e.Query.GetDetails(e.Cashier, foreign.Id));
                // сортировка: новые сверху
                Assert.True(e.Query.Search(e.Owner, new SaleFilter())[0].Id > e.Query.Search(e.Owner, new SaleFilter())[1].Id);
            }
        }

        [Fact]
        public void Schema_checks_reject_bad_rows()
        {
            using (var e = new Env())
            {
                var shift = e.Shifts.Open(e.Owner, Money.Zero);
                using (var c = e.T.Db.Open())
                {
                    Exec(c, $"INSERT INTO kassa_movements(shift_id,user_id,type,amount_minor,reason,created_at) VALUES({shift.Id},{e.Owner.Id},'kassa_in',0,'x','t')", true);
                    Exec(c, $"INSERT INTO kassa_movements(shift_id,user_id,type,amount_minor,reason,created_at) VALUES({shift.Id},{e.Owner.Id},'kassa_in',100,'  ','t')", true);
                    Exec(c, $"INSERT INTO kassa_movements(shift_id,user_id,type,amount_minor,reason,created_at) VALUES({shift.Id},{e.Owner.Id},'oops',100,'x','t')", true);
                    Exec(c, $"INSERT INTO refunds(original_sale_id,user_id,reason,amount_minor,payment_method,created_at) VALUES(999,{e.Owner.Id},'x',100,'cash','t')", true); // FK
                }
            }
        }

        private static void Exec(SQLiteConnection c, string sql, bool expectFail)
        {
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = sql;
                if (expectFail) Assert.Throws<SQLiteException>(() => cmd.ExecuteNonQuery()); else cmd.ExecuteNonQuery();
            }
        }
    }
}
