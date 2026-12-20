using System.Linq;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Xunit;

namespace Notikikassa.Data.Tests
{
    public class CatalogBrowserTests
    {
        private readonly Xunit.Abstractions.ITestOutputHelper output;
        public CatalogBrowserTests(Xunit.Abstractions.ITestOutputHelper output) { this.output = output; }

        [Theory]
        [InlineData(10000)]
        [InlineData(50000)]
        [InlineData(100000)]
        public void Large_catalog_pages_and_exact_scan(int count)
        {
            using (var t = new TempDb())
            {
                Seed(t.Db, count);
                var browser = new CatalogBrowser(t.Db);
                var cashier = new User { IsActive = true, Role = Role.Cashier };
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var first = browser.Page(cashier, "", null, 0, true);
                Assert.Equal(CatalogBrowser.PageSize + 1, first.Count);
                output.WriteLine("Rows {0}, first page {1} ms", count, timer.ElapsedMilliseconds);
                timer.Restart();
                var last = browser.Page(cashier, "мышь", 1, count / CatalogBrowser.PageSize - 1, true);
                Assert.Equal(CatalogBrowser.PageSize, last.Count);
                Assert.Empty(last.Select(x => x.Item.Id).Intersect(first.Select(x => x.Item.Id)));
                Assert.All(last, x => Assert.Null(x.Item.PurchasePrice));
                output.WriteLine("Filtered last page {0} ms", timer.ElapsedMilliseconds);
                timer.Restart();
                Assert.Equal((long)count, browser.Scan(cashier, "BC-" + count).Item.Id);
                Assert.Null(browser.Scan(cashier, "BC-0"));
                output.WriteLine("Exact hit + miss {0} ms", timer.ElapsedMilliseconds);
            }
        }

        private static void Seed(Db db, int count)
        {
            new MigrationRunner(db).Migrate();
            using (var c = db.Open())
            using (var cmd = Sql.Cmd(c, @"
INSERT INTO categories(id,name,uid,created_at) VALUES(1,'Тест','category','2026-01-01T00:00:00.000Z');
WITH RECURSIVE nums(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM nums WHERE n<@count)
INSERT INTO catalog_items(id,uid,type,category_id,name,sku,barcode,sale_price_minor,purchase_price_minor,created_at,updated_at)
SELECT n,printf('%032x',n),'product',1,'Мышь '||n,'SKU-'||n,'BC-'||n,500,200,'2026-01-01T00:00:00.000Z','2026-01-01T00:00:00.000Z' FROM nums", "@count", count))
                cmd.ExecuteNonQuery();
        }

        [Fact]
        public void Scanner_probes_all_four_code_indexes_without_a_catalog_scan()
        {
            using (var t = new TempDb())
            {
                Seed(t.Db, 2);
                var plan = new System.Collections.Generic.List<string>();
                using (var c = t.Db.Open())
                using (var cmd = Sql.Cmd(c, "EXPLAIN QUERY PLAN " + CatalogBrowser.IndexedScan("i.id"), "@code", "BC-2"))
                using (var r = cmd.ExecuteReader())
                    while (r.Read()) plan.Add(r.GetString(3));
                foreach (var index in new[] { "ix_active_inventory_code", "ix_active_serial_number", "ix_catalog_scan_barcode", "ix_catalog_scan_sku" })
                    Assert.Contains(plan, x => x.Contains("SEARCH") && x.Contains(index));
                Assert.DoesNotContain(plan, x => x.StartsWith("SCAN "));
            }
        }

        [Fact]
        public void Exact_barcode_ignores_partial_matches_and_refuses_sku_collision()
        {
            using (var t = new TempDb())
            {
                Seed(t.Db, 100);
                var browser = new CatalogBrowser(t.Db);
                var user = new User { IsActive = true, Role = Role.Cashier };
                Assert.Equal(1L, browser.Scan(user, " bc-1 ").Item.Id);
                using (var c = t.Db.Open())
                using (var cmd = Sql.Cmd(c, "UPDATE catalog_items SET sku='bc-1' WHERE id=1")) cmd.ExecuteNonQuery();
                Assert.Equal(1L, browser.Scan(user, "BC-1").Item.Id);
                Assert.Null(browser.Scan(user, "BC-"));
                Assert.Null(browser.Scan(user, "SKU-2"));
                using (var c = t.Db.Open())
                using (var cmd = Sql.Cmd(c, "UPDATE catalog_items SET sku='BC-1' WHERE id=99")) cmd.ExecuteNonQuery();
                Assert.Null(browser.Scan(user, "BC-1"));
            }
        }

        [Fact]
        public void Pages_are_stable_and_cost_is_owner_only()
        {
            using (var t = new TempDb())
            {
                Seed(t.Db, 80);
                var browser = new CatalogBrowser(t.Db);
                var user = new User { IsActive = true, Role = Role.Cashier };
                var first = browser.Page(user, "мышь", 1, 0, true);
                Assert.Equal(41, first.Count);
                Assert.All(first, row => Assert.Null(row.Item.PurchasePrice));
                var second = browser.Page(user, "", null, 1, true);
                Assert.Equal(first.Last().Item.Id, second.First().Item.Id);
                Assert.Empty(browser.Page(user, "%", null, 0, true));
                user.Role = Role.Owner;
                Assert.NotNull(browser.Page(user, "BC-80", null, 0, false).Single().Item.PurchasePrice);
                user.IsActive = false;
                Assert.Throws<AccessDeniedException>(() => browser.Page(user, "", null, 0, true));
            }
        }
    }
}
