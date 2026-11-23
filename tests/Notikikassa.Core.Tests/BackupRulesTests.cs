using System;
using System.Collections.Generic;
using System.Linq;
using Notikikassa.Core.Backup;
using Xunit;

namespace Notikikassa.Core.Tests
{
    public class BackupRulesTests
    {
        private static BackupFile F(BackupKind k, DateTime localDay, int hour = 12)
        {
            var utc = new DateTime(localDay.Year, localDay.Month, localDay.Day, hour, 0, 0, DateTimeKind.Local).ToUniversalTime();
            return new BackupFile { FileName = BackupNaming.Build(k, utc), Kind = k, CreatedUtc = utc };
        }

        // ---- имена ----
        [Fact]
        public void Name_roundtrip_and_kinds()
        {
            var t = new DateTime(2026, 11, 17, 14, 30, 5, DateTimeKind.Utc);
            foreach (BackupKind k in Enum.GetValues(typeof(BackupKind)))
            {
                var name = BackupNaming.Build(k, t);
                Assert.True(BackupNaming.TryParse(name, 123, out var f));
                Assert.Equal(k, f.Kind); Assert.Equal(t, f.CreatedUtc); Assert.Equal(123, f.SizeBytes);
            }
            Assert.Equal("notiki-kassa_20261117-143005_auto.zip", BackupNaming.Build(BackupKind.Auto, t));
        }

        [Theory]
        [InlineData("")] [InlineData("random.zip")] [InlineData("notiki-kassa_20261117-143005_weird.zip")]
        [InlineData("notiki-kassa_notadate_auto.zip")] [InlineData("notiki-kassa_20261117-143005_auto.zip.tmp")] [InlineData("notiki-kassa_20261117-143005.zip")]
        public void Foreign_or_temp_files_are_not_backups(string name) => Assert.False(BackupNaming.TryParse(name, 0, out _));

        // ---- ротация ----
        [Fact]
        public void Keeps_30_daily_and_8_weekly_deletes_the_rest()
        {
            var today = new DateTime(2026, 11, 17);
            var files = Enumerable.Range(0, 120).Select(i => F(BackupKind.Auto, today.AddDays(-i))).ToList();
            var del = BackupRetention.SelectToDelete(files).Select(f => f.FileName).ToHashSet();
            var kept = files.Where(f => !del.Contains(f.FileName)).ToList();

            // последние 30 дней сохранены целиком
            for (var i = 0; i < 30; i++) Assert.Contains(F(BackupKind.Auto, today.AddDays(-i)).FileName, kept.Select(k => k.FileName));
            // старше 30 дней — не более одной в неделю и не более 8 недель всего
            var weeks = kept.Select(f => BackupRetention.WeekStart(f.CreatedUtc.ToLocalTime().Date)).Distinct().Count();
            Assert.True(weeks <= BackupRetention.WeeklyToKeep + 5); // недели внутри 30-дневного окна считаются отдельно
            Assert.InRange(kept.Count, 30, 30 + BackupRetention.WeeklyToKeep);
            Assert.True(del.Count > 0);
            // самая старая из 120 удалена
            Assert.Contains(F(BackupKind.Auto, today.AddDays(-119)).FileName, del);
        }

        [Fact]
        public void Same_day_duplicates_keep_only_the_newest()
        {
            var day = new DateTime(2026, 11, 17);
            var a = F(BackupKind.Auto, day, 9); var b = F(BackupKind.Auto, day, 15);
            var del = BackupRetention.SelectToDelete(new[] { a, b });
            Assert.Single(del);
            Assert.Equal(a.FileName, del[0].FileName);
        }

        [Fact]
        public void Manual_backups_are_never_deleted_and_safety_backups_keep_last_five()
        {
            var today = new DateTime(2026, 11, 17);
            var files = new List<BackupFile>();
            for (var i = 0; i < 200; i++) files.Add(F(BackupKind.Manual, today.AddDays(-i)));
            for (var i = 0; i < 8; i++) files.Add(F(BackupKind.PreUpdate, today.AddDays(-i)));
            for (var i = 0; i < 7; i++) files.Add(F(BackupKind.PreRestore, today.AddDays(-i)));
            var del = BackupRetention.SelectToDelete(files);
            Assert.DoesNotContain(del, f => f.Kind == BackupKind.Manual);
            Assert.Equal(3, del.Count(f => f.Kind == BackupKind.PreUpdate));
            Assert.Equal(2, del.Count(f => f.Kind == BackupKind.PreRestore));
            // удаляются самые старые, а не свежие
            Assert.DoesNotContain(del, f => f.CreatedUtc >= F(BackupKind.PreUpdate, today.AddDays(-4)).CreatedUtc && f.Kind == BackupKind.PreUpdate);
        }

        [Fact]
        public void Few_backups_are_all_kept() =>
            Assert.Empty(BackupRetention.SelectToDelete(Enumerable.Range(0, 10).Select(i => F(BackupKind.Auto, new DateTime(2026, 11, 17).AddDays(-i)))));

        [Fact]
        public void Week_start_is_monday()
        {
            Assert.Equal(new DateTime(2026, 11, 16), BackupRetention.WeekStart(new DateTime(2026, 11, 22))); // воскресенье
            Assert.Equal(new DateTime(2026, 11, 16), BackupRetention.WeekStart(new DateTime(2026, 11, 16)));
        }

        // ---- статус ----
        [Fact]
        public void Status_never_ok_stale()
        {
            var now = new DateTime(2026, 11, 17, 12, 0, 0, DateTimeKind.Utc);
            Assert.Equal(BackupHealth.Never, BackupStatus.Evaluate(null, now));
            Assert.Equal(BackupHealth.Ok, BackupStatus.Evaluate(now.AddHours(-47), now));
            Assert.Equal(BackupHealth.Stale, BackupStatus.Evaluate(now.AddHours(-49), now));
            Assert.Null(BackupStatus.Warning(now.AddHours(-1), now));
            Assert.Contains("ни разу", BackupStatus.Warning(null, now));
            Assert.Contains("5 дн.", BackupStatus.Warning(now.AddDays(-5), now));
        }

        // ---- настройки и манифест ----
        [Fact]
        public void Settings_roundtrip_and_defaults()
        {
            var s = new AppSettings { BackupFolder = @"E:\Backups", LastBackupUtc = new DateTime(2026, 11, 17, 8, 0, 0, DateTimeKind.Utc), MaxImageMb = 7 };
            var r = AppSettings.Parse(s.ToText());
            Assert.Equal(@"E:\Backups", r.BackupFolder); Assert.Equal(s.LastBackupUtc, r.LastBackupUtc); Assert.Equal(7, r.MaxImageMb);
            Assert.Equal(7L * 1024 * 1024, r.MaxImageBytes);
            var d = AppSettings.Parse("");
            Assert.Null(d.BackupFolder); Assert.Null(d.LastBackupUtc); Assert.Equal(10, d.MaxImageMb);
        }

        [Theory]
        [InlineData("MaxImageMb=0")] [InlineData("MaxImageMb=-5")] [InlineData("MaxImageMb=abc")] [InlineData("MaxImageMb=500")]
        public void Bad_image_limit_falls_back_to_default(string text) => Assert.Equal(10, AppSettings.Parse(text).MaxImageMb);

        [Fact]
        public void Ini_ignores_comments_and_garbage()
        {
            var d = IniText.Parse("# comment\r\nA = 1\r\nnoequals\r\n=x\r\nB=two=2\r\n");
            Assert.Equal("1", d["A"]); Assert.Equal("two=2", d["B"]); Assert.Equal(2, d.Count);
        }

        // ---- защита восстановления ----
        [Fact]
        public void Restore_guard_rejects_newer_or_unknown_schema()
        {
            Assert.Null(RestoreGuard.Check(5, 5));
            Assert.Null(RestoreGuard.Check(3, 5));
            Assert.Contains("более новой", RestoreGuard.Check(6, 5));
            Assert.NotNull(RestoreGuard.Check(null, 5));
            Assert.NotNull(RestoreGuard.Check(0, 5));
        }
    }
}
