using System.Linq;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Xunit;

namespace Notikikassa.Data.Tests
{
    public class CatalogBrowserTests
    {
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
