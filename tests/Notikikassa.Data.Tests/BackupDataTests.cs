using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Notikikassa.Core;
using Notikikassa.Core.Backup;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Xunit;

namespace Notikikassa.Data.Tests
{
    public class BackupDataTests
    {
        [Fact]
        public void SettingsUpdatesPreserveIndependentFieldsAndRecoverPreviousFile()
        {
            using (var db = new TempDb())
            {
                var path = Path.Combine(db.Dir, "settings.ini");
                var store = new SettingsStore(path);
                System.Threading.Tasks.Parallel.Invoke(
                    () => store.Update(s => s.MaxImageMb = 24),
                    () => new SettingsStore(path).Update(s => s.BackupFolder = "external"));
                Assert.Equal(24, store.Load().MaxImageMb);
                Assert.Equal("external", store.Load().BackupFolder);
                store.Update(s => s.MaxImageMb = 12);
                File.Delete(path);
                Assert.Equal(24, store.Load().MaxImageMb);
                Assert.Empty(Directory.GetFiles(db.Dir, "*.tmp"));
            }
        }

        private class Clock : IClock { public DateTime UtcNow { get; set; } = new DateTime(2026, 11, 17, 8, 0, 0, DateTimeKind.Utc); }

        private class Env : IDisposable
        {
            public TempDb T = new TempDb(); public AppPaths Paths; public Clock Clock = new Clock();
            public SettingsStore Settings; public MigrationRunner Migrations; public BackupService Backup;
            public User Owner; public CatalogService Catalog; public long CategoryId;

            public Env()
            {
                Paths = new AppPaths(T.Dir); Paths.EnsureCreated();
                Settings = new SettingsStore(Paths.SettingsFile);
                Migrations = new MigrationRunner(T.Db); Migrations.Migrate();
                var users = new UserRepository(T.Db); var audit = new AuditLogRepository(T.Db, Clock);
                Owner = new AuthService(users, audit, Clock, new LoginThrottle(Clock), 100).CreateOwner("Владелец", "owner", "1234");
                Catalog = new CatalogService(new CategoryRepository(T.Db), new CatalogRepository(T.Db), audit, Clock);
                CategoryId = Catalog.SaveCategory(Owner, new Category { Name = "Мыши" }).Id;
                Backup = new BackupService(Paths, T.Db, Settings, Migrations, Clock, "test");
            }

            public long AddItem(string name) => Catalog.Save(Owner, new CatalogItem { Name = name, CategoryId = CategoryId, SalePrice = Money.FromTenge(1000) }).Id;
            public int ItemCount() => Catalog.Search(Owner, "", null, includeInactive: true).Count;
            public void Dispose() => T.Dispose();
        }

        private static string ExternalDir() => Path.Combine(Path.GetTempPath(), "nk-ext-" + Guid.NewGuid().ToString("N"));

        [Fact]
        public void Backup_and_restore_roundtrip_restores_db_images_and_keeps_safety_copy()
        {
            using (var e = new Env())
            {
                e.AddItem("Мышь А");
                var img = Path.Combine(e.Paths.ProductImages, "a.jpg"); File.WriteAllBytes(img, new byte[] { 1, 2, 3, 4 });
                var result = e.Backup.Create(BackupKind.Manual);
                Assert.True(result.FullSuccess); Assert.True(File.Exists(result.LocalPath));
                using (var zip = ZipFile.OpenRead(result.LocalPath))
                {
                    var names = zip.Entries.Select(x => x.FullName).ToList();
                    Assert.Contains("notiki-kassa.db", names); Assert.Contains("manifest.ini", names); Assert.Contains("Images/Products/a.jpg", names);
                }
                Assert.Equal(e.Clock.UtcNow, e.Settings.Load().LastBackupUtc);

                // после копии данные меняются
                e.AddItem("Мышь Б"); File.Delete(img); File.WriteAllBytes(Path.Combine(e.Paths.ProductImages, "new.jpg"), new byte[] { 9 });
                Assert.Equal(2, e.ItemCount());

                e.Clock.UtcNow = e.Clock.UtcNow.AddHours(1);
                var restore = e.Backup.Restore(result.LocalPath);

                Assert.Equal(1, e.ItemCount());
                Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(img));
                Assert.False(File.Exists(Path.Combine(e.Paths.ProductImages, "new.jpg")));
                Assert.NotNull(restore.SafetyBackupPath);
                Assert.True(File.Exists(restore.SafetyBackupPath));
                Assert.Contains(e.Backup.List(), f => f.Kind == BackupKind.PreRestore);
                Assert.True(new MigrationRunner(e.T.Db).IntegrityOk());
            }
        }

        [Fact]
        public void Backup_contains_data_still_sitting_in_wal()
        {
            using (var e = new Env())
            {
                e.AddItem("В WAL"); // запись только что сделана, чекпойнта не было
                var r = e.Backup.Create(BackupKind.Manual);
                e.AddItem("Позже");
                e.Backup.Restore(r.LocalPath);
                Assert.Equal(1, e.ItemCount());
            }
        }

        [Fact]
        public void Missing_external_folder_is_reported_and_not_counted_as_success()
        {
            using (var e = new Env())
            {
                var gone = ExternalDir(); // не существует: «носитель не подключён»
                e.Settings.Save(new AppSettings { BackupFolder = gone });
                var r = e.Backup.Create(BackupKind.Auto);
                Assert.True(File.Exists(r.LocalPath));        // локальная копия сохранена
                Assert.True(r.ExternalConfigured);
                Assert.NotNull(r.ExternalError);
                Assert.False(r.FullSuccess);
                Assert.Null(e.Settings.Load().LastBackupUtc); // успех не объявлен
                Assert.Equal(gone, e.Settings.Load().BackupFolder); // настройка не потеряна
            }
        }

        [Fact]
        public void External_folder_receives_copy_and_marks_success()
        {
            using (var e = new Env())
            {
                var ext = ExternalDir(); Directory.CreateDirectory(ext);
                try
                {
                    e.Settings.Save(new AppSettings { BackupFolder = ext });
                    var r = e.Backup.Create(BackupKind.Auto);
                    Assert.True(r.FullSuccess);
                    Assert.True(File.Exists(r.ExternalPath));
                    Assert.Equal(new FileInfo(r.LocalPath).Length, new FileInfo(r.ExternalPath).Length);
                    Assert.Equal(e.Clock.UtcNow, e.Settings.Load().LastBackupUtc);
                }
                finally { Directory.Delete(ext, true); }
            }
        }

        [Fact]
        public void Corrupt_archive_is_rejected_and_current_data_untouched()
        {
            using (var e = new Env())
            {
                e.AddItem("Мышь");
                var bad = Path.Combine(e.T.Dir, "bad.zip"); File.WriteAllBytes(bad, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
                Assert.Throws<ValidationException>(() => e.Backup.Restore(bad));
                Assert.Throws<ValidationException>(() => e.Backup.Restore(Path.Combine(e.T.Dir, "nope.zip")));
                Assert.Equal(1, e.ItemCount());
                Assert.DoesNotContain(e.Backup.List(), f => f.Kind == BackupKind.PreRestore); // до проверки ничего не трогали
            }
        }

        [Fact]
        public void Archive_without_manifest_or_with_broken_db_is_rejected()
        {
            using (var e = new Env())
            {
                var noManifest = Path.Combine(e.T.Dir, "nomanifest.zip");
                using (var z = ZipFile.Open(noManifest, ZipArchiveMode.Create)) z.CreateEntryFromFile(e.Paths.DbFile, "notiki-kassa.db");
                Assert.Throws<ValidationException>(() => e.Backup.Restore(noManifest));

                var brokenDb = Path.Combine(e.T.Dir, "broken.zip");
                using (var z = ZipFile.Open(brokenDb, ZipArchiveMode.Create))
                {
                    var en = z.CreateEntry("notiki-kassa.db"); using (var s = en.Open()) s.Write(new byte[2048].Select(_ => (byte)0x55).ToArray(), 0, 2048);
                    var m = z.CreateEntry("manifest.ini"); using (var w = new StreamWriter(m.Open())) w.Write("Format=1\n");
                }
                Assert.Throws<ValidationException>(() => e.Backup.Restore(brokenDb));
                Assert.Equal(0, e.ItemCount());
            }
        }

        [Fact]
        public void Zip_slip_paths_are_rejected()
        {
            using (var e = new Env())
            {
                var evil = Path.Combine(e.T.Dir, "evil.zip");
                using (var z = ZipFile.Open(evil, ZipArchiveMode.Create))
                {
                    var en = z.CreateEntry("../evil.txt"); using (var w = new StreamWriter(en.Open())) w.Write("x");
                }
                Assert.Throws<ValidationException>(() => e.Backup.Restore(evil));
                Assert.False(File.Exists(Path.Combine(e.Paths.Temp, "evil.txt")));
                Assert.False(File.Exists(Path.Combine(e.Paths.Root, "evil.txt")));
            }
        }

        [Fact]
        public void Backup_from_newer_schema_is_refused_by_older_app()
        {
            using (var e = new Env())
            {
                var r = e.Backup.Create(BackupKind.Manual); // схема = 5
                var olderApp = new MigrationRunner(e.T.Db, new[] { new KeyValuePair<int, string>(1, "SELECT 1;"), new KeyValuePair<int, string>(2, "SELECT 1;") });
                var svc = new BackupService(e.Paths, e.T.Db, e.Settings, olderApp, e.Clock, "old");
                var ex = Assert.Throws<ValidationException>(() => svc.Restore(r.LocalPath));
                Assert.Contains("более новой", ex.Message);
            }
        }

        [Fact]
        public void Same_day_auto_backups_are_thinned_to_newest()
        {
            using (var e = new Env())
            {
                var first = e.Backup.Create(BackupKind.Auto).LocalPath;
                e.Clock.UtcNow = e.Clock.UtcNow.AddMinutes(30);
                var second = e.Backup.Create(BackupKind.Auto).LocalPath;
                Assert.False(File.Exists(first));
                Assert.True(File.Exists(second));
                Assert.Single(e.Backup.List());
            }
        }

        [Fact]
        public void Manual_and_old_daily_backups_survive_retention_rules()
        {
            using (var e = new Env())
            {
                e.Backup.Create(BackupKind.Manual);
                for (var d = 0; d < 3; d++) { e.Clock.UtcNow = e.Clock.UtcNow.AddDays(1); e.Backup.Create(BackupKind.Auto); }
                Assert.Equal(4, e.Backup.List().Count);
                Assert.Contains(e.Backup.List(), f => f.Kind == BackupKind.Manual);
            }
        }

        [Fact]
        public void Pending_migrations_and_latest_version_are_reported()
        {
            using (var t = new TempDb())
            {
                var partial = new MigrationRunner(t.Db, new[] { new KeyValuePair<int, string>(1, "CREATE TABLE x(id INTEGER);"), new KeyValuePair<int, string>(2, "CREATE TABLE y(id INTEGER);") });
                Assert.Equal(2, partial.PendingCount());
                partial.Migrate();
                Assert.Equal(0, partial.PendingCount());
                var full = new MigrationRunner(t.Db, new[] { new KeyValuePair<int, string>(1, "-"), new KeyValuePair<int, string>(2, "-"), new KeyValuePair<int, string>(3, "CREATE TABLE z(id INTEGER);") });
                Assert.Equal(3, full.LatestVersion);
                Assert.Equal(1, full.PendingCount());
            }
        }

        [Fact]
        public void Settings_store_roundtrip_on_disk()
        {
            using (var t = new TempDb())
            {
                var store = new SettingsStore(Path.Combine(t.Dir, "s", "settings.ini"));
                Assert.Null(store.Load().BackupFolder);
                store.Save(new AppSettings { BackupFolder = @"E:\Копии", MaxImageMb = 5 });
                var l = store.Load();
                Assert.Equal(@"E:\Копии", l.BackupFolder); Assert.Equal(5, l.MaxImageMb);
            }
        }
    }
}
