using System;
using System.Data.SQLite;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Xunit;

namespace Notikikassa.Data.Tests
{
    /// <summary>
    /// Финансовая операция и её запись аудита — одна транзакция (ревью PR #1, К-1):
    /// если аудит не записался, операции тоже нет, и повторное нажатие не создаёт дубль.
    /// </summary>
    public class AtomicityDataTests
    {
        private class Clock : IClock { public DateTime UtcNow { get; set; } = DateTime.UtcNow; }

        private class Env : IDisposable
        {
            public TempDb T = new TempDb(); public Clock Clock = new Clock();
            public User Owner, Cashier; public long ItemId;
            public SaleService Sales; public ShiftService Shifts; public RefundService Refunds; public ShiftRepository ShiftRepo; public UserService Users;

            public Env()
            {
                new MigrationRunner(T.Db).Migrate();
                var users = new UserRepository(T.Db); var audit = new AuditLogRepository(T.Db, Clock);
                ShiftRepo = new ShiftRepository(T.Db);
                Owner = new AuthService(users, audit, Clock, new LoginThrottle(Clock), 100).CreateOwner("Владелец", "owner", "1234");
                Users = new UserService(users, audit, Clock, 100, ShiftRepo);
                Cashier = Users.CreateCashier(Owner, "Айдар", "aidar", "5678");
                var catalogRepo = new CatalogRepository(T.Db);
                var cat = new CatalogService(new CategoryRepository(T.Db), catalogRepo, audit, Clock);
                var c = cat.SaveCategory(Owner, new Category { Name = "Мыши" });
                ItemId = cat.Save(Owner, new CatalogItem { Name = "Мышь", CategoryId = c.Id, SalePrice = Money.FromTenge(5000) }).Id;
                Sales = new SaleService(catalogRepo, new SaleRepository(T.Db), ShiftRepo, audit, Clock);
                Shifts = new ShiftService(ShiftRepo, audit, Clock);
                Refunds = new RefundService(new RefundRepository(T.Db), new SaleQueryRepository(T.Db), ShiftRepo, audit, Clock);
            }

            public Sale Sell(User u, int qty, PaymentMethod m = PaymentMethod.Cash)
            {
                var cart = new Cart(); var i = new CatalogRepository(T.Db).GetById(ItemId); cart.Add(i); cart.SetQuantity(i.Id, qty);
                return Sales.Complete(u, cart, m);
            }

            public long Count(string table, string where = "1=1") => Scalar("SELECT COUNT(*) FROM " + table + " WHERE " + where);
            public long Scalar(string sql) { using (var c = T.Db.Open()) using (var cmd = c.CreateCommand()) { cmd.CommandText = sql; return Convert.ToInt64(cmd.ExecuteScalar()); } }
            public void Exec(string sql) { using (var c = T.Db.Open()) using (var cmd = c.CreateCommand()) { cmd.CommandText = sql; cmd.ExecuteNonQuery(); } }

            /// <summary>Имитация сбоя записи аудита (диск, блокировка): любая вставка в audit_log падает.</summary>
            public void BreakAudit() => Exec("CREATE TRIGGER test_fail_audit BEFORE INSERT ON audit_log BEGIN SELECT RAISE(ABORT, 'audit down'); END;");
            public void FixAudit() => Exec("DROP TRIGGER test_fail_audit");
            public void Dispose() => T.Dispose();
        }

        [Fact]
        public void Sale_is_not_saved_when_audit_fails_and_retry_creates_exactly_one_sale()
        {
            using (var e = new Env())
            {
                e.Shifts.Open(e.Cashier, Money.Zero);
                e.BreakAudit();
                Assert.Throws<SQLiteException>(() => e.Sell(e.Cashier, 2));
                Assert.Equal(0, e.Count("sales"));
                Assert.Equal(0, e.Count("sale_items"));

                e.FixAudit();
                var sale = e.Sell(e.Cashier, 2); // повторное нажатие после сбоя
                Assert.Equal(1, e.Count("sales"));
                Assert.Equal(1, e.Count("audit_log", $"action='sale_completed' AND entity_id={sale.Id}"));
            }
        }

        [Fact]
        public void Refund_is_not_saved_when_audit_fails()
        {
            using (var e = new Env())
            {
                e.Shifts.Open(e.Owner, Money.Zero);
                var sale = e.Sell(e.Owner, 2, PaymentMethod.KaspiTransfer);
                e.BreakAudit();
                Assert.Throws<SQLiteException>(() => e.Refunds.RefundFull(e.Owner, sale.Id, "брак"));
                Assert.Equal(0, e.Count("refunds"));
                Assert.Equal(0, e.Count("refund_items"));
                e.FixAudit();
                var r = e.Refunds.RefundFull(e.Owner, sale.Id, "брак");
                Assert.Equal(1, e.Count("audit_log", $"action='refund_created' AND entity_id={r.Id}"));
            }
        }

        [Fact]
        public void Shift_open_close_and_cash_movements_are_atomic_with_audit()
        {
            using (var e = new Env())
            {
                e.BreakAudit();
                Assert.Throws<SQLiteException>(() => e.Shifts.Open(e.Cashier, Money.FromTenge(1000)));
                Assert.Equal(0, e.Count("kassa_shifts"));
                e.FixAudit();

                var shift = e.Shifts.Open(e.Cashier, Money.FromTenge(1000));
                e.BreakAudit();
                Assert.Throws<SQLiteException>(() => e.Shifts.CashIn(e.Cashier, Money.FromTenge(500), "размен"));
                Assert.Throws<SQLiteException>(() => e.Shifts.CashOut(e.Cashier, Money.FromTenge(500), "инкассация"));
                Assert.Equal(0, e.Count("kassa_movements"));
                Assert.Throws<SQLiteException>(() => e.Shifts.Close(e.Cashier, Money.FromTenge(1000)));
                Assert.Equal(1, e.Count("kassa_shifts", "status='open'"));
                e.FixAudit();

                e.Shifts.Close(e.Cashier, Money.FromTenge(1000));
                Assert.Equal(1, e.Count("audit_log", $"action='shift_opened' AND entity_id={shift.Id}"));
                Assert.Equal(1, e.Count("audit_log", $"action='shift_closed' AND entity_id={shift.Id}"));
            }
        }

        [Fact]
        public void Close_with_stale_expected_amount_is_refused_inside_transaction()
        {
            using (var e = new Env())
            {
                var shift = e.Shifts.Open(e.Cashier, Money.FromTenge(1000));
                var stale = e.ShiftRepo.GetOpenForUser(e.Cashier.Id);
                stale.ExpectedClosingAmount = e.Shifts.Expected(stale);
                e.Sell(e.Cashier, 1); // наличная продажа после расчёта ожидаемой суммы
                stale.ActualClosingAmount = stale.ExpectedClosingAmount; stale.Difference = Money.Zero;
                stale.ClosedAt = DateTime.UtcNow; stale.Status = ShiftStatus.Closed;
                Assert.Throws<ValidationException>(() => e.ShiftRepo.Close(stale));
                Assert.Equal(1, e.Count("kassa_shifts", "status='open'"));
            }
        }

        [Fact]
        public void Cash_out_is_rechecked_inside_transaction()
        {
            using (var e = new Env())
            {
                var shift = e.Shifts.Open(e.Cashier, Money.FromTenge(1000));
                var m = new CashMovement { ShiftId = shift.Id, UserId = e.Cashier.Id, Type = CashMovementType.CashOut, Amount = Money.FromTenge(1001), Reason = "x", CreatedAt = DateTime.UtcNow };
                Assert.Throws<ValidationException>(() => e.ShiftRepo.AddMovement(m));
                Assert.Equal(0, e.Count("kassa_movements"));
            }
        }

        [Fact]
        public void Owner_closes_shift_of_other_cashier_and_cashier_with_open_shift_cannot_be_disabled()
        {
            using (var e = new Env())
            {
                var shift = e.Shifts.Open(e.Cashier, Money.FromTenge(1000));
                e.Sell(e.Cashier, 1);
                Assert.Throws<ValidationException>(() => e.Users.SetActive(e.Owner, e.Cashier.Id, false));
                Assert.Throws<AccessDeniedException>(() => e.Shifts.CloseShiftOf(e.Cashier, shift.Id, Money.Zero));

                var closed = e.Shifts.CloseShiftOf(e.Owner, shift.Id, Money.FromTenge(5900));
                Assert.Equal(Money.FromTenge(6000), closed.ExpectedClosingAmount);
                Assert.Equal(Money.FromTenge(-100), closed.Difference);
                Assert.Equal(e.Cashier.Id, e.ShiftRepo.GetById(shift.Id).CashierId); // смена осталась сменой кассира
                Assert.Equal(1, e.Count("audit_log", $"action='shift_closed_by_owner' AND user_id={e.Owner.Id} AND entity_id={shift.Id}"));

                e.Users.SetActive(e.Owner, e.Cashier.Id, false); // после закрытия смены отключение разрешено
            }
        }
    }
}
