using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Xunit;

namespace Notikikassa.Data.Tests
{
    public class TempDb : IDisposable
    {
        public string Dir = Path.Combine(Path.GetTempPath(), "nk-" + Guid.NewGuid().ToString("N"));
        public Db Db;
        public TempDb()
        {
            var paths = new AppPaths(Dir); paths.EnsureCreated();
            Db = new Db(paths.DbFile);
        }
        public void Dispose()
        {
            SQLiteConnection.ClearAllPools();
            try { Directory.Delete(Dir, true); } catch { }
        }
    }

    public class MigrationTests
    {
        [Fact]
        public void Migrates_empty_db_and_is_idempotent()
        {
            using (var t = new TempDb())
            {
                var m = new MigrationRunner(t.Db);
                Assert.Equal(m.LatestVersion, m.Migrate());
                Assert.Equal(m.LatestVersion, m.Migrate()); // повторный запуск ничего не меняет
                Assert.True(m.LatestVersion >= 10);
                Assert.True(m.IntegrityOk());
            }
        }

        [Fact]
        public void Failed_migration_rolls_back_and_keeps_previous_version()
        {
            using (var t = new TempDb())
            {
                var good = new KeyValuePair<int, string>(1, "CREATE TABLE a(id INTEGER);");
                var bad = new KeyValuePair<int, string>(2, "CREATE TABLE b(id INTEGER); INSERT INTO missing VALUES(1);");
                Assert.Throws<InvalidOperationException>(() => new MigrationRunner(t.Db, new[] { good, bad }).Migrate());
                var m = new MigrationRunner(t.Db, new[] { good });
                Assert.Equal(1, m.CurrentVersion());
                using (var c = t.Db.Open())
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name='b'";
                    Assert.Equal(0L, (long)cmd.ExecuteScalar());
                }
            }
        }

        [Fact]
        public void Foreign_keys_and_wal_are_on()
        {
            using (var t = new TempDb())
            {
                new MigrationRunner(t.Db).Migrate();
                using (var c = t.Db.Open())
                {
                    Assert.Equal(1L, Scalar(c, "PRAGMA foreign_keys"));
                    using (var cmd = c.CreateCommand()) { cmd.CommandText = "PRAGMA journal_mode"; Assert.Equal("wal", ((string)cmd.ExecuteScalar()).ToLowerInvariant()); }
                    Assert.Throws<SQLiteException>(() => Scalar(c, "INSERT INTO catalog_items(type,category_id,name,sale_price_minor,created_at,updated_at) VALUES('product',999,'x',100,'a','b')"));
                }
            }
        }

        private static long Scalar(SQLiteConnection c, string sql) { using (var cmd = c.CreateCommand()) { cmd.CommandText = sql; return Convert.ToInt64(cmd.ExecuteScalar()); } }
    }

    public class RepositoryTests
    {
        private class Clock : IClock { public DateTime UtcNow => DateTime.UtcNow; }

        [Fact]
        public void Owner_flow_and_catalog_search_work_end_to_end()
        {
            using (var t = new TempDb())
            {
                new MigrationRunner(t.Db).Migrate();
                var clock = new Clock();
                var users = new UserRepository(t.Db);
                var audit = new AuditLogRepository(t.Db, clock);
                var auth = new AuthService(users, audit, clock, new LoginThrottle(clock), 100);
                Assert.True(auth.NeedsFirstRun());
                var owner = auth.CreateOwner("Владелец", "owner", "1234");
                Assert.False(auth.NeedsFirstRun());
                Assert.Equal(Role.Owner, auth.Login("OWNER", "1234").Role);

                var catalog = new CatalogService(new CategoryRepository(t.Db), new CatalogRepository(t.Db), audit, clock);
                var cat = catalog.SaveCategory(owner, new Category { Name = "Мыши" });
                catalog.Save(owner, new CatalogItem { Name = "Мышь Logitech M185", Sku = "M185", Barcode = "4890", CategoryId = cat.Id, SalePrice = Money.FromTenge(5000), PurchasePrice = Money.FromTenge(3500) });
                var off = catalog.Save(owner, new CatalogItem { Name = "Старая мышь", CategoryId = cat.Id, SalePrice = Money.FromTenge(1000) });
                catalog.SetActive(owner, off.Id, false);

                Assert.Single(catalog.Search(owner, "m185", null));
                Assert.Single(catalog.Search(owner, "4890", null));
                Assert.Empty(catalog.Search(owner, "100%", null));
                var all = catalog.Search(owner, "", null, includeInactive: true);
                Assert.Equal(2, all.Count);
                Assert.True(all[0].IsActive); // активные первыми
                Assert.Equal(500000, all[0].SalePrice.Minor);
            }
        }
    }
}

namespace Notikikassa.Data.Tests
{
    public class TableRebuildMigrationTests
    {
        private static long Count(Db db, string sql) { using (var c = db.Open()) using (var cmd = c.CreateCommand()) { cmd.CommandText = sql; return Convert.ToInt64(cmd.ExecuteScalar()); } }
        private static void Run(Db db, string sql) { using (var c = db.Open()) using (var cmd = c.CreateCommand()) { cmd.CommandText = sql; cmd.ExecuteNonQuery(); } }

        // Миграция с маркером -- no-fk пересоздаёт родительскую таблицу, на которую ссылается дочерняя.
        private const string Rebuild = @"-- no-fk
CREATE TABLE parent_new (id INTEGER PRIMARY KEY, kind TEXT NOT NULL CHECK (kind IN ('a','b')));
INSERT INTO parent_new SELECT id, kind FROM parent;
DROP TABLE parent;
ALTER TABLE parent_new RENAME TO parent;";

        private static MigrationRunner Prepare(TempDb t, string migration2)
        {
            var first = new MigrationRunner(t.Db, new[] { new KeyValuePair<int, string>(1,
                "CREATE TABLE parent (id INTEGER PRIMARY KEY, kind TEXT NOT NULL CHECK (kind IN ('a')));" +
                "CREATE TABLE child (id INTEGER PRIMARY KEY, parent_id INTEGER NOT NULL REFERENCES parent(id));" +
                "INSERT INTO parent VALUES (1,'a'),(2,'a'); INSERT INTO child VALUES (10,1),(11,2);") });
            first.Migrate();
            return new MigrationRunner(t.Db, new[] { new KeyValuePair<int, string>(1, "-"), new KeyValuePair<int, string>(2, migration2) });
        }

        [Fact]
        public void No_fk_migration_rebuilds_a_referenced_table_and_keeps_data_and_foreign_keys_on()
        {
            using (var t = new TempDb())
            {
                var runner = Prepare(t, Rebuild);
                Assert.Equal(2, runner.Migrate());
                Assert.Equal(2, Count(t.Db, "SELECT COUNT(*) FROM parent")); Assert.Equal(2, Count(t.Db, "SELECT COUNT(*) FROM child"));
                Run(t.Db, "INSERT INTO parent VALUES (3,'b')");                        // новое допустимое значение CHECK
                Assert.Throws<SQLiteException>(() => Run(t.Db, "INSERT INTO parent VALUES (4,'zzz')"));
                Assert.Throws<SQLiteException>(() => Run(t.Db, "INSERT INTO child VALUES (12, 999)"));   // внешний ключ по-прежнему работает
                Assert.True(runner.IntegrityOk());
            }
        }

        [Fact]
        public void No_fk_migration_that_orphans_rows_is_rolled_back_and_foreign_keys_are_restored()
        {
            using (var t = new TempDb())
            {
                var runner = Prepare(t, "-- no-fk\nDELETE FROM parent WHERE id = 1;");     // у child остаётся сирота
                var ex = Assert.Throws<InvalidOperationException>(() => runner.Migrate());
                Assert.Contains("внешние ключи", ex.Message);
                Assert.Equal(2, Count(t.Db, "SELECT COUNT(*) FROM parent"));               // откат: родитель на месте
                Assert.Equal(1, runner.CurrentVersion());
                Assert.Throws<SQLiteException>(() => Run(t.Db, "INSERT INTO child VALUES (13, 999)")); // FK включены на новых соединениях
            }
        }

        [Fact]
        public void Real_migration_008_keeps_existing_sales_and_accepts_the_new_methods()
        {
            using (var t = new TempDb())
            {
                // база версии 7 с продажами старыми способами (в т.ч. с возвратом), затем реальная миграция 008
                var all = new MigrationRunner(t.Db);
                var upToSeven = typeof(MigrationRunner).Assembly;
                var runner7 = new MigrationRunner(t.Db, ReadEmbedded(upToSeven, 7));
                runner7.Migrate();
                Run(t.Db, "INSERT INTO users(name,login,password_hash,password_salt,role,is_active,created_at,updated_at) VALUES('o','o','h','s','owner',1,'t','t')");
                Run(t.Db, "INSERT INTO categories(name,sort_order,is_active,created_at) VALUES('c',0,1,'t')");
                Run(t.Db, "INSERT INTO catalog_items(type,category_id,name,sale_price_minor,is_active,created_at,updated_at) VALUES('product',1,'m',500000,1,'t','t')");
                Run(t.Db, "INSERT INTO kassa_shifts(cashier_id,opening_amount_minor,opened_at,status) VALUES(1,0,'t','open')");
                Run(t.Db, "INSERT INTO sales(sale_number,cashier_id,shift_id,subtotal_minor,total_minor,payment_method,status,created_at,completed_at) VALUES('S1',1,1,500000,500000,'card','completed','t','t'),('S2',1,1,500000,500000,'cash','completed','t','t')");
                Run(t.Db, "INSERT INTO sale_items(sale_id,catalog_item_id,item_name_snapshot,item_type_snapshot,quantity,unit_price_minor,line_total_minor) VALUES(1,1,'m','product',1,500000,500000)");
                Run(t.Db, "INSERT INTO refunds(original_sale_id,user_id,shift_id,reason,amount_minor,payment_method,created_at) VALUES(1,1,1,'r',500000,'card','t')");
                Run(t.Db, "INSERT INTO refund_items(refund_id,sale_item_id,quantity,amount_minor) VALUES(1,1,1,500000)");
                var uidsBefore = Count(t.Db, "SELECT COUNT(DISTINCT uid) FROM sales");

                Assert.Equal(all.LatestVersion, all.Migrate()); // 008 и все последующие применились

                Assert.Equal(2, Count(t.Db, "SELECT COUNT(*) FROM sales")); Assert.Equal(1, Count(t.Db, "SELECT COUNT(*) FROM refunds"));
                Assert.Equal(1, Count(t.Db, "SELECT COUNT(*) FROM sales WHERE payment_method='card'"));      // старое значение читается
                Assert.Equal(uidsBefore, Count(t.Db, "SELECT COUNT(DISTINCT uid) FROM sales"));
                Run(t.Db, "INSERT INTO sales(sale_number,cashier_id,shift_id,subtotal_minor,total_minor,payment_method,status,created_at,completed_at) VALUES('S3',1,1,1,1,'kaspi','completed','t','t'),('S4',1,1,1,1,'qr','completed','t','t')");
                Assert.Throws<SQLiteException>(() => Run(t.Db, "INSERT INTO sales(sale_number,cashier_id,shift_id,subtotal_minor,total_minor,payment_method,status,created_at,completed_at) VALUES('S5',1,1,1,1,'bitcoin','completed','t','t')"));
                Assert.Throws<SQLiteException>(() => Run(t.Db, "INSERT INTO sale_items(sale_id,catalog_item_id,item_name_snapshot,item_type_snapshot,quantity,unit_price_minor,line_total_minor) VALUES(999,1,'x','product',1,1,1)"));
                Assert.True(all.IntegrityOk());
            }
        }

        [Fact]
        public void Real_migrations_009_010_apply_to_a_base_with_two_open_shifts_and_start_the_outbox()
        {
            using (var t = new TempDb())
            {
                // База версии 8 (прежняя программа): две смены открыты одновременно.
                new MigrationRunner(t.Db, ReadEmbedded(typeof(MigrationRunner).Assembly, 8)).Migrate();
                Run(t.Db, "INSERT INTO users(name,login,password_hash,password_salt,role,is_active,created_at,updated_at) VALUES('o','o','h','s','owner',1,'t','t'),('c','c','h','s','cashier',1,'t','t')");
                Run(t.Db, "INSERT INTO kassa_shifts(cashier_id,opening_amount_minor,opened_at,status) VALUES(1,0,'t','open'),(2,0,'t','open')");

                var all = new MigrationRunner(t.Db);
                Assert.Equal(all.LatestVersion, all.Migrate());       // обновление не падает на «грязных» данных
                Assert.Equal(2, Count(t.Db, "SELECT COUNT(*) FROM kassa_shifts WHERE status='open'"));
                Assert.Equal(0, Count(t.Db, "SELECT COUNT(*) FROM sync_outbox"));
                Assert.Equal(0, Count(t.Db, "SELECT CAST(value AS INTEGER) FROM app_meta WHERE key='outbox_last_seq'"));
                // Лишняя смена закрывается; новую смену второго сотрудника не даёт открыть уже триггер (его прежняя смена закрыта).
                Run(t.Db, "UPDATE kassa_shifts SET status='closed', closed_at='t', expected_closing_amount_minor=0, actual_closing_amount_minor=0, difference_minor=0 WHERE id=2");
                Assert.Throws<SQLiteException>(() => Run(t.Db, "INSERT INTO kassa_shifts(cashier_id,opening_amount_minor,opened_at,status) VALUES(2,0,'t','open')"));
                Assert.Throws<SQLiteException>(() => Run(t.Db, "UPDATE kassa_shifts SET status='open' WHERE id=2"));
                Assert.True(all.IntegrityOk());
            }
        }

        private static List<KeyValuePair<int, string>> ReadEmbedded(System.Reflection.Assembly asm, int maxVersion)
        {
            var list = new List<KeyValuePair<int, string>>();
            foreach (var name in asm.GetManifestResourceNames().Where(n => n.EndsWith(".sql")))
            {
                var m = System.Text.RegularExpressions.Regex.Match(name, @"(\d{3})_[^.]*\.sql$");
                if (!m.Success || int.Parse(m.Groups[1].Value) > maxVersion) continue;
                using (var s = asm.GetManifestResourceStream(name)) using (var r = new System.IO.StreamReader(s))
                    list.Add(new KeyValuePair<int, string>(int.Parse(m.Groups[1].Value), r.ReadToEnd()));
            }
            return list;
        }
    }
}
