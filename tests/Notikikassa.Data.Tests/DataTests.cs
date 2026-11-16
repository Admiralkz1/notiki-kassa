using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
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
                Assert.Equal(6, m.Migrate());
                Assert.Equal(6, m.Migrate());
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
