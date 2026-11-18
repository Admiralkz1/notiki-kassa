using System;
using System.Linq;
using System.Text.RegularExpressions;
using Notikikassa.Core;
using Notikikassa.Core.Backup;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Xunit;

namespace Notikikassa.Data.Tests
{
    public class IdentityDataTests
    {
        private class Clock : IClock { public DateTime UtcNow { get; set; } = DateTime.UtcNow; }

        private class Env : IDisposable
        {
            public TempDb T = new TempDb(); public Clock Clock = new Clock(); public AppPaths Paths;
            public AppMetaRepository Meta; public User Owner, Cashier; public long MouseId, CategoryId;
            public SaleService Sales; public ShiftService Shifts; public RefundService Refunds; public CatalogRepository CatalogRepo;
            public BackupService Backup; public SettingsStore Settings; public MigrationRunner Migrations;

            public Env()
            {
                Paths = new AppPaths(T.Dir); Paths.EnsureCreated();
                Migrations = new MigrationRunner(T.Db); Migrations.Migrate();
                Meta = new AppMetaRepository(T.Db);
                var users = new UserRepository(T.Db); var audit = new AuditLogRepository(T.Db, Clock);
                Owner = new AuthService(users, audit, Clock, new LoginThrottle(Clock), 100).CreateOwner("Владелец", "owner", "1234");
                Cashier = new UserService(users, audit, Clock, 100).CreateCashier(Owner, "Айдар", "aidar", "5678");
                CatalogRepo = new CatalogRepository(T.Db);
                var cat = new CatalogService(new CategoryRepository(T.Db), CatalogRepo, audit, Clock);
                CategoryId = cat.SaveCategory(Owner, new Category { Name = "Мыши" }).Id;
                MouseId = cat.Save(Owner, new CatalogItem { Name = "Мышь", CategoryId = CategoryId, SalePrice = Money.FromTenge(5000) }).Id;
                var shifts = new ShiftRepository(T.Db);
                Sales = new SaleService(CatalogRepo, new SaleRepository(T.Db), shifts, audit, Clock);
                Shifts = new ShiftService(shifts, audit, Clock);
                Refunds = new RefundService(new RefundRepository(T.Db), new SaleQueryRepository(T.Db), shifts, audit, Clock);
                Settings = new SettingsStore(Paths.SettingsFile);
                Backup = new BackupService(Paths, T.Db, Settings, Migrations, Clock, "test");
            }

            public Sale Sell(int qty = 1)
            {
                var cart = new Cart(); var i = CatalogRepo.GetById(MouseId); cart.Add(i); cart.SetQuantity(i.Id, qty);
                return Sales.Complete(Cashier, cart, PaymentMethod.Cash);
            }

            public string Scalar(string sql) { using (var c = T.Db.Open()) using (var cmd = c.CreateCommand()) { cmd.CommandText = sql; var v = cmd.ExecuteScalar(); return v == null || v is DBNull ? null : v.ToString(); } }
            public void Dispose() => T.Dispose();
        }

        [Fact]
        public void Database_has_a_stable_random_id_and_empty_terminal_by_default()
        {
            using (var e = new Env())
            {
                Assert.Matches("^[0-9a-f]{32}$", e.Meta.DatabaseId);
                Assert.Equal("", e.Meta.TerminalCode); Assert.Equal("", e.Meta.BranchName);
                var id = e.Meta.DatabaseId;
                new MigrationRunner(e.T.Db).Migrate();            // повторный запуск миграций ничего не меняет
                Assert.Equal(id, e.Meta.DatabaseId);
                e.Meta.SaveIdentity("Филиал", "A1");
                Assert.Equal(id, e.Meta.DatabaseId);               // смена кода не меняет идентификатор базы
            }
        }

        [Fact]
        public void Every_new_record_gets_a_unique_uid()
        {
            using (var e = new Env())
            {
                e.Shifts.Open(e.Cashier, Money.Zero); e.Shifts.Open(e.Owner, Money.Zero);
                var s1 = e.Sell(3); var s2 = e.Sell(1);
                e.Shifts.CashIn(e.Cashier, Money.FromTenge(100), "размен");
                e.Refunds.Refund(e.Owner, s1.Id, new[] { new RefundLineRequest { SaleItemId = s1.Items[0].Id, Quantity = 1 } }, "брак");

                foreach (var t in new[] { "users", "categories", "catalog_items", "kassa_shifts", "kassa_movements", "sales", "sale_items", "refunds", "refund_items" })
                {
                    Assert.Equal("0", e.Scalar($"SELECT COUNT(*) FROM {t} WHERE uid IS NULL OR length(uid) <> 32"));
                    Assert.Equal(e.Scalar($"SELECT COUNT(*) FROM {t}"), e.Scalar($"SELECT COUNT(DISTINCT uid) FROM {t}"));
                }
                Assert.Matches("^[0-9a-f]{32}$", s1.Uid);
                Assert.NotEqual(s1.Uid, s2.Uid);
                Assert.NotEqual(s1.Items[0].Uid, s2.Items[0].Uid);
                Assert.Matches("^[0-9a-f]{32}$", e.Owner.Uid);
            }
        }

        [Fact]
        public void Records_added_behind_the_repositories_still_get_uid_and_terminal_code()
        {
            using (var e = new Env())
            {
                e.Meta.SaveIdentity("", "B2");
                e.Shifts.Open(e.Cashier, Money.Zero);
                var shiftId = e.Scalar("SELECT id FROM kassa_shifts LIMIT 1");
                e.Scalar($"INSERT INTO sales(sale_number,cashier_id,shift_id,subtotal_minor,total_minor,payment_method,status,created_at,completed_at) VALUES('RAW',{e.Cashier.Id},{shiftId},1,1,'cash','completed','t','t')");
                Assert.Matches("^[0-9a-f]{32}$", e.Scalar("SELECT uid FROM sales WHERE sale_number='RAW'"));
                Assert.Equal("B2", e.Scalar("SELECT terminal_code FROM sales WHERE sale_number='RAW'"));
            }
        }

        [Fact]
        public void Duplicate_uid_is_rejected_by_the_database()
        {
            using (var e = new Env())
            {
                var existing = e.Scalar("SELECT uid FROM categories LIMIT 1");
                Assert.Throws<System.Data.SQLite.SQLiteException>(() =>
                    e.Scalar($"INSERT INTO categories(uid,name,sort_order,is_active,created_at) VALUES('{existing}','Другая',0,1,'t')"));
            }
        }

        [Fact]
        public void Without_terminal_code_numbers_use_the_old_format_and_rows_have_no_terminal()
        {
            using (var e = new Env())
            {
                e.Shifts.Open(e.Cashier, Money.Zero);
                var s = e.Sell();
                Assert.Matches(@"^NC-\d{8}-0001$", s.SaleNumber);
                Assert.Null(e.Scalar("SELECT terminal_code FROM sales WHERE id=" + s.Id));
            }
        }

        [Fact]
        public void With_terminal_code_numbers_carry_it_and_sequences_are_separate_per_prefix()
        {
            using (var e = new Env())
            {
                e.Shifts.Open(e.Cashier, Money.Zero);
                var plain = e.Sell();                              // до задания кода
                e.Meta.SaveIdentity("Филиал 1", "a1");             // нормализуется в A1
                Assert.Equal("A1", e.Meta.TerminalCode);
                var a = e.Sell(); var b = e.Sell();
                Assert.Matches(@"^NC-A1-\d{8}-0001$", a.SaleNumber);
                Assert.Matches(@"^NC-A1-\d{8}-0002$", b.SaleNumber);
                Assert.Matches(@"^NC-\d{8}-0001$", plain.SaleNumber);   // старый номер не изменился
                Assert.Equal("A1", e.Scalar("SELECT terminal_code FROM sales WHERE id=" + a.Id));
                Assert.Null(e.Scalar("SELECT terminal_code FROM sales WHERE id=" + plain.Id));

                e.Meta.SaveIdentity("Филиал 1", "B2");             // смена кода: отсчёт под новым префиксом с 0001
                Assert.Matches(@"^NC-B2-\d{8}-0001$", e.Sell().SaleNumber);
            }
        }

        [Fact]
        public void Invalid_identity_is_rejected_and_nothing_is_saved()
        {
            using (var e = new Env())
            {
                e.Meta.SaveIdentity("Старый", "A1");
                Assert.Throws<ValidationException>(() => e.Meta.SaveIdentity("Новый", "TOOLONGCODE"));
                Assert.Throws<ValidationException>(() => e.Meta.SaveIdentity("Новый", "а 1"));
                Assert.Throws<ValidationException>(() => e.Meta.SaveIdentity(new string('x', 61), "C3"));
                Assert.Equal("A1", e.Meta.TerminalCode); Assert.Equal("Старый", e.Meta.BranchName);
                e.Meta.SaveIdentity("Без кода", "");               // пустой код допустим: вернуть старый формат номеров
                Assert.Equal("", e.Meta.TerminalCode);
            }
        }

        [Fact]
        public void Failed_sale_leaves_no_uid_and_no_rows()
        {
            using (var e = new Env())
            {
                var shift = e.Shifts.Open(e.Cashier, Money.Zero);
                var sale = new Sale { CashierId = e.Cashier.Id, ShiftId = shift.Id, PaymentMethod = PaymentMethod.Cash, CreatedAt = e.Clock.UtcNow, CompletedAt = e.Clock.UtcNow,
                    Subtotal = Money.FromTenge(10000), Total = Money.FromTenge(10000) };
                sale.Items.Add(new SaleItem { CatalogItemId = e.MouseId, ItemNameSnapshot = "ok", Quantity = 1, UnitPrice = Money.FromTenge(5000) });
                sale.Items.Add(new SaleItem { CatalogItemId = 99999, ItemNameSnapshot = "нет", Quantity = 1, UnitPrice = Money.FromTenge(5000) });
                Assert.Throws<System.Data.SQLite.SQLiteException>(() => new SaleRepository(e.T.Db).CreateCompleted(sale));
                Assert.Null(sale.Uid); Assert.All(sale.Items, i => Assert.Null(i.Uid));
                Assert.Equal("0", e.Scalar("SELECT COUNT(*) FROM sales"));
            }
        }

        [Fact]
        public void Identity_travels_with_backup_and_restore()
        {
            using (var e = new Env())
            {
                e.Meta.SaveIdentity("Филиал 1", "A1");
                var dbId = e.Meta.DatabaseId;
                var backup = e.Backup.Create(BackupKind.Manual);

                e.Meta.SaveIdentity("Другое", "Z9");               // после копии идентичность изменилась
                e.Backup.Restore(backup.LocalPath);

                Assert.Equal("A1", e.Meta.TerminalCode);           // вернулось из копии
                Assert.Equal("Филиал 1", e.Meta.BranchName);
                Assert.Equal(dbId, e.Meta.DatabaseId);
            }
        }
    }
}
