using System;
using System.IO;
using Notikikassa.Core;
using Notikikassa.Core.Backup;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Notikikassa.Sync;
using Xunit;

namespace Notikikassa.Data.Tests
{
    /// <summary>Ревью PR #1: К-2 (атомарная замена базы), В-4 (что будет потеряно), С-1 (частичное восстановление).</summary>
    public class RestoreSafetyDataTests
    {
        private class Clock : IClock { public DateTime UtcNow { get; set; } = new DateTime(2026, 11, 17, 8, 0, 0, DateTimeKind.Utc); }

        private class Env : IDisposable
        {
            public TempDb T = new TempDb(); public AppPaths Paths; public Clock Clock = new Clock();
            public BackupService Backup; public User Owner; public long ItemId;
            public SaleService Sales; public ShiftService Shifts;

            public Env()
            {
                Paths = new AppPaths(T.Dir); Paths.EnsureCreated();
                var migrations = new MigrationRunner(T.Db); migrations.Migrate();
                var users = new UserRepository(T.Db); var audit = new AuditLogRepository(T.Db, Clock);
                Owner = new AuthService(users, audit, Clock, new LoginThrottle(Clock), 100).CreateOwner("Владелец", "owner", "1234");
                var catalogRepo = new CatalogRepository(T.Db);
                var cat = new CatalogService(new CategoryRepository(T.Db), catalogRepo, audit, Clock);
                var c = cat.SaveCategory(Owner, new Category { Name = "Мыши" });
                ItemId = cat.Save(Owner, new CatalogItem { Name = "Мышь", CategoryId = c.Id, SalePrice = Money.FromTenge(1000) }).Id;
                var shiftRepo = new ShiftRepository(T.Db);
                Sales = new SaleService(catalogRepo, new SaleRepository(T.Db), shiftRepo, audit, Clock);
                Shifts = new ShiftService(shiftRepo, audit, Clock);
                Backup = new BackupService(Paths, T.Db, new SettingsStore(Paths.SettingsFile), migrations, Clock, "test", new DpapiDeviceKeyStore(Paths.DeviceKeyFile));
            }

            public void Sell()
            {
                var cart = new Cart(); cart.Add(new CatalogRepository(T.Db).GetById(ItemId));
                Sales.Complete(Owner, cart, PaymentMethod.Cash);
            }

            /// <summary>Сливает WAL в основной файл, чтобы копия файла базы была полной.</summary>
            public void Checkpoint() { using (var c = T.Db.Open()) using (var cmd = c.CreateCommand()) { cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)"; cmd.ExecuteScalar(); } }
            public long Scalar(string sql) { using (var c = T.Db.Open()) using (var cmd = c.CreateCommand()) { cmd.CommandText = sql; return Convert.ToInt64(cmd.ExecuteScalar()); } }
            public void Dispose() => T.Dispose();
        }

        [Fact]
        public void Preview_shows_backup_date_operations_after_it_and_open_shifts()
        {
            using (var e = new Env())
            {
                var backup = e.Backup.Create(BackupKind.Manual).LocalPath;
                e.Clock.UtcNow = e.Clock.UtcNow.AddHours(2);
                e.Shifts.Open(e.Owner, Money.FromTenge(500));
                e.Sell(); e.Sell();
                e.Shifts.CashIn(e.Owner, Money.FromTenge(100), "размен");

                var p = e.Backup.Preview(backup);
                Assert.Equal(new DateTime(2026, 11, 17, 8, 0, 0, DateTimeKind.Utc), p.BackupCreatedUtc);
                Assert.Equal(2, p.SalesAfter);
                Assert.Equal(Money.FromTenge(2000).Minor, p.SalesAfterTotalMinor);
                Assert.Equal(1, p.MovementsAfter);
                Assert.Equal(1, p.OpenShifts);
                Assert.Equal(2, e.Scalar("SELECT COUNT(*) FROM sales")); // предпросмотр ничего не меняет
            }
        }

        [Fact]
        public void Restore_replaces_database_atomically_and_records_it_in_audit()
        {
            using (var e = new Env())
            {
                Assert.Equal(0, e.Scalar("UPDATE app_meta SET value='0' WHERE key='receipt_originals_suspended' RETURNING value"));
                var backup = e.Backup.Create(BackupKind.Manual).LocalPath;
                e.Shifts.Open(e.Owner, Money.Zero); e.Sell();
                var r = e.Backup.Restore(backup, e.Owner.Id);
                Assert.True(r.DatabaseReplaced);
                Assert.False(r.IsPartial);
                Assert.Equal(1, e.Scalar("SELECT value FROM app_meta WHERE key='receipt_originals_suspended'"));
                Assert.False(File.Exists(e.Backup.StagedDbFile)); // подготовленный файл не остаётся
                Assert.Equal(0, e.Scalar("SELECT COUNT(*) FROM sales"));
                Assert.Equal(1, e.Scalar("SELECT COUNT(*) FROM audit_log WHERE action='backup_restored'"));
            }
        }

        [Fact]
        public void Audit_failure_cannot_skip_reconciliation()
        {
            using (var e = new Env())
            {
                e.Scalar("INSERT OR REPLACE INTO app_meta VALUES('crm_device_public_id','registered')");
                e.Scalar("CREATE TRIGGER fail_audit BEFORE INSERT ON audit_log WHEN NEW.action='backup_restored' BEGIN SELECT RAISE(ABORT,'audit failed'); END");
                var zip = e.Backup.Create(BackupKind.Manual).LocalPath;
                var result = e.Backup.Restore(zip, e.Owner.Id);
                Assert.NotEmpty(result.Warnings);
                Assert.Equal(1, e.Scalar("SELECT value FROM app_meta WHERE key='reconcile_required'"));
                Assert.Throws<ValidationException>(() => e.Shifts.Open(e.Owner, Money.Zero));
            }
        }

        [Fact]
        public void Pre_registration_archive_cannot_remove_live_binding()
        {
            using (var e = new Env())
            {
                var zip = e.Backup.Create(BackupKind.Manual).LocalPath;
                e.Scalar("INSERT OR REPLACE INTO app_meta VALUES('crm_device_public_id','registered')");
                Assert.Throws<ValidationException>(() => e.Backup.Restore(zip, e.Owner.Id));
                Assert.Equal(1, e.Scalar("SELECT COUNT(*) FROM app_meta WHERE key='crm_device_public_id' AND value='registered'"));
            }
        }

        [Theory]
        [InlineData("unregistered")]
        [InlineData("matched")]
        [InlineData("wrong-device")]
        [InlineData("wrong-database")]
        [InlineData("wrong-url")]
        [InlineData("wrong-terminal")]
        [InlineData("legacy")]
        [InlineData("missing")]
        public void Interrupted_restore_checks_external_binding_before_activation(string scenario)
        {
            using (var e = new Env())
            {
                Assert.Equal(0, e.Scalar("UPDATE app_meta SET value='0' WHERE key='receipt_originals_suspended' RETURNING value"));
                var registered = scenario != "unregistered";
                if (registered)
                {
                    e.Scalar("INSERT OR REPLACE INTO app_meta VALUES('crm_device_public_id','registered'),('database_id','db1'),('terminal_code','T1'),('crm_base_url','https://crm.test')");
                    var keys = new DpapiDeviceKeyStore(e.Paths.DeviceKeyFile);
                    if (scenario == "legacy") keys.Save("test-token");
                    else if (scenario != "missing")
                        keys.SaveBound("test-token", scenario == "wrong-device" ? "other" : "registered",
                            scenario == "wrong-database" ? "db2" : "db1",
                            scenario == "wrong-url" ? "https://other.test" : "https://crm.test",
                            scenario == "wrong-terminal" ? "T2" : "T1");
                    if (scenario != "missing") Assert.Equal("test-token", keys.Load());
                }
                // Подготовленный файл при восстановлении — всегда база из копии (режим журнала DELETE), как здесь.
                var zip = e.Backup.Create(BackupKind.Manual).LocalPath;
                using (var archive = System.IO.Compression.ZipFile.OpenRead(zip))
                    System.IO.Compression.ZipFileExtensions.ExtractToFile(archive.GetEntry("notiki-kassa.db"), e.Backup.StagedDbFile, true);
                // Имитация старого сбоя «рабочая база удалена, подготовленная не переименована».
                System.Data.SQLite.SQLiteConnection.ClearAllPools();
                foreach (var s in new[] { "", "-wal", "-shm" }) if (File.Exists(e.Paths.DbFile + s)) File.Delete(e.Paths.DbFile + s);

                Assert.True(e.Backup.HasValidStagedDatabase());
                if (registered && scenario != "matched")
                {
                    Assert.Throws<ValidationException>(() => e.Backup.CompleteInterruptedRestore());
                    Assert.False(File.Exists(e.Paths.DbFile));
                    Assert.True(File.Exists(e.Backup.StagedDbFile));
                    return;
                }
                e.Backup.CompleteInterruptedRestore();
                Assert.Equal(registered ? 1 : 0, e.Scalar("SELECT COUNT(*) FROM app_meta WHERE key='reconcile_required' AND value='1'"));
                Assert.Equal(1, e.Scalar("SELECT value FROM app_meta WHERE key='receipt_originals_suspended'"));
                Assert.True(File.Exists(e.Paths.DbFile));
                Assert.False(e.Backup.HasValidStagedDatabase());
                Assert.Equal(1, e.Scalar("SELECT COUNT(*) FROM catalog_items"));
            }
        }

        [Fact]
        public void Failed_suspension_keeps_live_database()
        {
            using (var e = new Env())
            {
                e.Scalar("UPDATE app_meta SET value='0' WHERE key='receipt_originals_suspended'");
                e.Scalar("CREATE TRIGGER skip_lock BEFORE UPDATE ON app_meta WHEN NEW.key='receipt_originals_suspended' BEGIN SELECT RAISE(IGNORE); END");
                var backup = e.Backup.Create(BackupKind.Manual).LocalPath;
                e.Shifts.Open(e.Owner, Money.Zero);
                e.Sell();

                Assert.Throws<InvalidOperationException>(() => e.Backup.Restore(backup, e.Owner.Id));
                Assert.Equal(1, e.Scalar("SELECT COUNT(*) FROM sales"));
            }
        }

        [Fact]
        public void Damaged_staged_file_is_not_offered()
        {
            using (var e = new Env())
            {
                System.Data.SQLite.SQLiteConnection.ClearAllPools();
                File.WriteAllBytes(e.Backup.StagedDbFile, new byte[] { 1, 2, 3 });
                foreach (var s in new[] { "", "-wal", "-shm" }) if (File.Exists(e.Paths.DbFile + s)) File.Delete(e.Paths.DbFile + s);
                Assert.False(e.Backup.HasValidStagedDatabase());
                Assert.Throws<ValidationException>(() => e.Backup.CompleteInterruptedRestore());
            }
        }
    }
}
