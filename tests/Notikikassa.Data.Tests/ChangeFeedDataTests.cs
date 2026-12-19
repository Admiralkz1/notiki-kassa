using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Security.Cryptography;
using Newtonsoft.Json.Linq;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Notikikassa.Core.Sync;
using Xunit;

namespace Notikikassa.Data.Tests
{
    /// <summary>Шаг 1.4: лента изменений CRM на реальной SQLite — каталог, алиасы, сотрудники, курсор, импорт.</summary>
    public class ChangeFeedDataTests
    {
        private class Clock : IClock { public DateTime UtcNow { get; set; } = new DateTime(2026, 11, 26, 9, 0, 0, DateTimeKind.Utc); }

        private class Env : IDisposable
        {
            public TempDb T = new TempDb(); public Clock Clock = new Clock();
            public User Owner, Cashier; public Category Mice; public CatalogItem Mouse;
            public ChangeFeedStore Feed; public CatalogService Catalog; public UserRepository Users; public AuthService Auth; public SyncStateStore State;

            public Env()
            {
                new MigrationRunner(T.Db).Migrate();
                Users = new UserRepository(T.Db); var audit = new AuditLogRepository(T.Db, Clock);
                Auth = new AuthService(Users, audit, Clock, new LoginThrottle(Clock), 100);
                Owner = Auth.CreateOwner("Владелец", "owner", "1234");
                Cashier = new UserService(Users, audit, Clock, 100).CreateCashier(Owner, "Айдар", "aidar", "5678");
                State = new SyncStateStore(new AppMetaRepository(T.Db));
                Catalog = new CatalogService(new CategoryRepository(T.Db), new CatalogRepository(T.Db), audit, Clock) { CatalogManaged = () => State.CatalogManaged };
                Mice = Catalog.SaveCategory(Owner, new Category { Name = "Мыши" });
                Mouse = Catalog.Save(Owner, new CatalogItem { Name = "Мышь", Sku = "M185", CategoryId = Mice.Id, SalePrice = Money.FromTenge(5000), ImagePath = "img/m.png" });
                Feed = new ChangeFeedStore(T.Db);
            }

            public object One(string sql, params object[] kv)
            {
                using (var c = T.Db.Open()) using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = sql;
                    for (var i = 0; i < kv.Length; i += 2) cmd.Parameters.AddWithValue((string)kv[i], kv[i + 1]);
                    return cmd.ExecuteScalar();
                }
            }

            public void Dispose() => T.Dispose();
        }

        private static string U() => Identity.NewUid();

        private static ChangeItem Item(string uid, string categoryUid, string name, long price, bool active = true) => new ChangeItem
        { Type = "catalog_item", Uid = uid, CategoryUid = categoryUid, ItemType = "product", Name = name, SalePrice = price, IsActive = active };

        [Fact]
        public void Catalog_from_crm_is_applied_by_uid_keeps_local_photo_and_makes_the_catalog_managed()
        {
            using (var e = new Env())
            {
                var keyboards = U();
                e.Feed.ApplyPage(new List<ChangeItem>
                {
                    Item(e.Mouse.Uid, e.Mice.Uid, "Мышь M185", 550000),                     // позиция кассы после одобрения импорта
                    new ChangeItem { Type = "category", Uid = keyboards, Name = "Клавиатуры", SortOrder = 2, IsActive = true },
                    Item(U(), keyboards, "Клавиатура K120", 700000)
                }, 3);

                Assert.Equal("Мышь M185", (string)e.One("SELECT name FROM catalog_items WHERE uid=@u", "@u", e.Mouse.Uid));
                Assert.Equal(550000L, (long)e.One("SELECT sale_price_minor FROM catalog_items WHERE uid=@u", "@u", e.Mouse.Uid));
                Assert.Equal("img/m.png", (string)e.One("SELECT image_path FROM catalog_items WHERE uid=@u", "@u", e.Mouse.Uid));
                Assert.Equal(1L, (long)e.One("SELECT COUNT(*) FROM catalog_items WHERE name='Клавиатура K120' AND managed_by_crm=1"));
                Assert.Equal(3, e.Feed.Cursor);
                Assert.True(e.State.CatalogManaged);
                Assert.Throws<ValidationException>(() => e.Catalog.Save(e.Owner, e.Mouse));
                Assert.Equal(1L, (long)e.One("SELECT COUNT(*) FROM audit_log WHERE action='crm_changes_applied'"));
            }
        }

        private sealed class PhotoServer : ICatalogPhotoTransport
        {
            public int Uploads;
            public int Downloads;
            public byte[] Remote;
            public string UploadPhoto(SyncCredentials credentials, string uid, string sha256, byte[] contents)
            {
                Uploads++;
                return "saved";
            }

            public byte[] DownloadPhoto(SyncCredentials credentials, string uid, string sha256)
            {
                Downloads++;
                return Remote;
            }
        }

        [Fact]
        public void Photo_exchange_uploads_once_and_keeps_the_last_verified_photo_during_retries()
        {
            using (var e = new Env())
            {
                var directory = new AppPaths(e.T.Dir).ProductImages;
                e.One("UPDATE catalog_items SET image_path='original.png' WHERE id=@id", "@id", e.Mouse.Id);
                var local = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1 };
                var remote = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 2 };
                File.WriteAllBytes(Path.Combine(directory, "original.png"), local);
                string hash;
                using (var sha = SHA256.Create())
                    hash = BitConverter.ToString(sha.ComputeHash(remote)).Replace("-", "").ToLowerInvariant();
                var update = Item(e.Mouse.Uid, e.Mice.Uid, "Мышь M185", 550000);
                update.HasMainPhoto = true;
                update.MainPhotoHash = hash;
                e.Feed.ApplyPage(new[] { update }, 1);
                var server = new PhotoServer { Remote = local };
                var exchange = new CatalogPhotoExchange(e.T.Db, directory, server);
                var credentials = new SyncCredentials();

                Assert.NotNull(exchange.Sync(credentials));
                Assert.Equal("original.png", (string)e.One("SELECT image_path FROM catalog_items"));
                Assert.Equal(1, server.Uploads);

                update.MainPhotoHash = null;
                e.Feed.ApplyPage(new[] { update }, 2);
                Assert.Null(exchange.Sync(credentials));
                Assert.True(e.One("SELECT image_path FROM catalog_items") is DBNull);
                Assert.True(File.Exists(Path.Combine(directory, "original.png")));

                update.MainPhotoHash = hash;
                e.Feed.ApplyPage(new[] { update }, 3);
                server.Remote = remote;
                Assert.Null(exchange.Sync(credentials));
                var expected = "crm-" + hash + ".png";
                Assert.Equal(expected, (string)e.One("SELECT image_path FROM catalog_items"));
                Assert.Equal(remote, File.ReadAllBytes(Path.Combine(directory, expected)));
                Assert.True(File.Exists(Path.Combine(directory, "original.png")));
                Assert.Null(exchange.Sync(credentials));
                Assert.Equal(1, server.Uploads);
                Assert.Equal(2, server.Downloads);

                update.MainPhotoHash = null;
                e.Feed.ApplyPage(new[] { update }, 4);
                Assert.Null(exchange.Sync(credentials));
                Assert.True(e.One("SELECT image_path FROM catalog_items") is DBNull);
                Assert.True(File.Exists(Path.Combine(directory, expected)));
            }
        }

        [Fact]
        public void Purchase_cost_from_a_legacy_change_feed_is_ignored_by_the_kassa()
        {
            using (var e = new Env())
            {
                var incoming = Item(e.Mouse.Uid, e.Mice.Uid, "Мышь M185", 550000);
                incoming.PurchasePrice = 350000;

                e.Feed.ApplyPage(new List<ChangeItem> { incoming }, 1);

                Assert.True(e.One("SELECT purchase_price_minor FROM catalog_items WHERE uid=@u", "@u", e.Mouse.Uid) is DBNull);
                Assert.Null(e.Catalog.Search(e.Owner, "", null).Single().PurchasePrice);
            }
        }

        [Fact]
        public void A_local_category_with_the_same_name_takes_the_crm_uid()
        {
            using (var e = new Env())
            {
                var central = U();
                e.Feed.ApplyPage(new List<ChangeItem> { new ChangeItem { Type = "category", Uid = central, Name = "мыши", SortOrder = 1, IsActive = true } }, 1);
                Assert.Equal(1L, (long)e.One("SELECT COUNT(*) FROM categories"));
                Assert.Equal(central, (string)e.One("SELECT uid FROM categories WHERE id=@id", "@id", e.Mice.Id));
                Assert.Equal(e.Mice.Id, (long)e.One("SELECT category_id FROM catalog_items WHERE id=@id", "@id", e.Mouse.Id));
            }
        }

        [Fact]
        public void A_bad_page_changes_nothing_and_keeps_the_cursor()
        {
            using (var e = new Env())
            {
                Assert.Throws<ValidationException>(() => e.Feed.ApplyPage(new List<ChangeItem>
                {
                    Item(e.Mouse.Uid, e.Mice.Uid, "Переименована", 600000),
                    Item(U(), U(), "Без категории", 100)                                       // неизвестная категория
                }, 9));
                Assert.Equal("Мышь", (string)e.One("SELECT name FROM catalog_items WHERE id=@id", "@id", e.Mouse.Id));
                Assert.Equal(0, e.Feed.Cursor);
                Assert.False(e.State.CatalogManaged);
            }
        }

        [Fact]
        public void An_alias_disables_the_local_duplicate_and_keeps_its_sales_history()
        {
            using (var e = new Env())
            {
                var central = U();
                e.Feed.ApplyPage(new List<ChangeItem>
                {
                    Item(central, e.Mice.Uid, "Мышь Logitech M185", 500000),
                    new ChangeItem { Type = "catalog_alias", LocalUid = e.Mouse.Uid, ItemUid = central }
                }, 2);
                Assert.Equal(0L, (long)e.One("SELECT is_active FROM catalog_items WHERE id=@id", "@id", e.Mouse.Id));
                Assert.Equal(1L, (long)e.One("SELECT is_active FROM catalog_items WHERE uid=@u", "@u", central));
                Assert.Equal(central, (string)e.One("SELECT item_uid FROM catalog_item_aliases WHERE local_uid=@u", "@u", e.Mouse.Uid));
            }
        }

        [Fact]
        public void Staff_from_crm_needs_a_pin_and_disabled_staff_lose_access_at_once()
        {
            using (var e = new Env())
            {
                var newcomer = U();
                e.Feed.ApplyPage(new List<ChangeItem>
                {
                    new ChangeItem { Type = "staff", Uid = newcomer, Name = "Ерлан", Role = "cashier", Allowed = true },
                    new ChangeItem { Type = "staff", Uid = e.Cashier.Uid, Name = "Айдар", Role = "cashier", Allowed = false }
                }, 2);
                var login = (string)e.One("SELECT login FROM users WHERE uid=@u", "@u", newcomer);
                Assert.StartsWith("crm-", login);
                Assert.Equal(1L, (long)e.One("SELECT needs_pin FROM users WHERE uid=@u", "@u", newcomer));
                Assert.Throws<ValidationException>(() => e.Auth.Login(login, ""));
                Assert.Throws<ValidationException>(() => e.Auth.Login("aidar", "5678"));     // отключён в CRM
                Assert.False(e.Users.GetById(e.Cashier.Id).IsActive);
            }
        }

        [Fact]
        public void The_last_active_owner_is_never_disabled_by_the_feed()
        {
            using (var e = new Env())
            {
                e.Feed.ApplyPage(new List<ChangeItem> { new ChangeItem { Type = "staff", Uid = e.Owner.Uid, Name = "Владелец", Role = "cashier", Allowed = false } }, 1);
                var owner = e.Users.GetById(e.Owner.Id);
                Assert.True(owner.IsActive);
                Assert.Equal(Role.Owner, owner.Role);
                Assert.Equal(1L, (long)e.One("SELECT COUNT(*) FROM audit_log WHERE action='crm_last_owner_kept'"));
                Assert.Equal(1, e.Feed.Cursor);
            }
        }

        [Fact]
        public void Import_json_has_uids_and_no_password_hashes_or_photos()
        {
            using (var e = new Env())
            {
                var src = new ImportSource(e.T.Db);
                var catalog = JObject.Parse(src.CatalogImportJson("db1"));
                Assert.Equal("db1", (string)catalog["database_id"]);
                Assert.Equal("db1", (string)catalog["import_uid"]);
                Assert.Equal(e.Mice.Uid, (string)catalog["categories"][0]["uid"]);
                Assert.Equal(e.Mouse.Uid, (string)catalog["items"][0]["uid"]);
                Assert.Equal(e.Mice.Uid, (string)catalog["items"][0]["category_uid"]);
                Assert.Equal(500000L, (long)catalog["items"][0]["sale_price"]);
                Assert.Null(catalog["items"][0]["image_path"]);

                var staff = src.StaffImportJson("db1");
                Assert.DoesNotContain("password", staff);
                Assert.DoesNotContain("1234", staff);
                Assert.Equal(2, JObject.Parse(staff)["staff"].Count());
            }
        }
    }
}
