using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Notikikassa.Core.Backup
{
    public enum BackupKind { Auto, Manual, PreUpdate, PreRestore }

    public class BackupFile
    {
        public string FileName { get; set; }
        public BackupKind Kind { get; set; }
        public DateTime CreatedUtc { get; set; }
        public long SizeBytes { get; set; }
    }

    public static class BackupNaming
    {
        public const string Prefix = "notiki-kassa_";
        public const string Extension = ".zip";

        private static string KindText(BackupKind k)
        {
            switch (k)
            {
                case BackupKind.Auto: return "auto";
                case BackupKind.Manual: return "manual";
                case BackupKind.PreUpdate: return "preupdate";
                default: return "prerestore";
            }
        }

        public static string KindTitle(BackupKind k)
        {
            switch (k)
            {
                case BackupKind.Auto: return "Автоматическая";
                case BackupKind.Manual: return "Ручная";
                case BackupKind.PreUpdate: return "Перед обновлением";
                default: return "Перед восстановлением";
            }
        }

        /// <summary>notiki-kassa_20261117-143000_auto.zip (время UTC, чтобы имена сортировались и не зависели от часового пояса).</summary>
        public static string Build(BackupKind kind, DateTime utc) =>
            Prefix + utc.ToUniversalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "_" + KindText(kind) + Extension;

        public static bool TryParse(string fileName, long size, out BackupFile file)
        {
            file = null;
            if (string.IsNullOrEmpty(fileName)) return false;
            var name = System.IO.Path.GetFileName(fileName);
            if (!name.StartsWith(Prefix, StringComparison.Ordinal) || !name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)) return false;
            var core = name.Substring(Prefix.Length, name.Length - Prefix.Length - Extension.Length);
            var parts = core.Split('_');
            if (parts.Length != 2) return false;
            if (!DateTime.TryParseExact(parts[0], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc)) return false;
            BackupKind kind;
            switch (parts[1])
            {
                case "auto": kind = BackupKind.Auto; break;
                case "manual": kind = BackupKind.Manual; break;
                case "preupdate": kind = BackupKind.PreUpdate; break;
                case "prerestore": kind = BackupKind.PreRestore; break;
                default: return false;
            }
            file = new BackupFile { FileName = name, Kind = kind, CreatedUtc = utc, SizeBytes = size };
            return true;
        }
    }

    /// <summary>
    /// Хранение: автоматические — по одной на каждый из последних 30 дней с копиями + по одной на каждую из последних 8 недель.
    /// Ручные копии не удаляются. «Перед обновлением/восстановлением» — храним последние 5 каждого вида.
    /// </summary>
    public static class BackupRetention
    {
        public const int DailyToKeep = 30;
        public const int WeeklyToKeep = 8;
        public const int SafetyToKeep = 5;

        public static IList<BackupFile> SelectToDelete(IEnumerable<BackupFile> files)
        {
            var all = files.ToList();
            var toDelete = new List<BackupFile>();

            var auto = all.Where(f => f.Kind == BackupKind.Auto).OrderByDescending(f => f.CreatedUtc).ToList();
            var keep = new HashSet<string>();

            foreach (var g in auto.GroupBy(f => f.CreatedUtc.ToLocalTime().Date).OrderByDescending(g => g.Key).Take(DailyToKeep))
                keep.Add(g.First().FileName); // самая свежая за день

            foreach (var g in auto.GroupBy(f => WeekStart(f.CreatedUtc.ToLocalTime().Date)).OrderByDescending(g => g.Key).Take(WeeklyToKeep))
                keep.Add(g.First().FileName); // самая свежая за неделю

            toDelete.AddRange(auto.Where(f => !keep.Contains(f.FileName)));

            foreach (var kind in new[] { BackupKind.PreUpdate, BackupKind.PreRestore })
                toDelete.AddRange(all.Where(f => f.Kind == kind).OrderByDescending(f => f.CreatedUtc).Skip(SafetyToKeep));

            return toDelete;
        }

        public static DateTime WeekStart(DateTime date) => date.Date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
    }

    public enum BackupHealth { Never, Ok, Stale }

    public static class BackupStatus
    {
        public static readonly TimeSpan WarnAfter = TimeSpan.FromDays(2);

        public static BackupHealth Evaluate(DateTime? lastSuccessUtc, DateTime nowUtc)
        {
            if (!lastSuccessUtc.HasValue) return BackupHealth.Never;
            return nowUtc - lastSuccessUtc.Value > WarnAfter ? BackupHealth.Stale : BackupHealth.Ok;
        }

        /// <summary>Текст предупреждения для владельца или null, если всё в порядке.</summary>
        public static string Warning(DateTime? lastSuccessUtc, DateTime nowUtc)
        {
            switch (Evaluate(lastSuccessUtc, nowUtc))
            {
                case BackupHealth.Never: return "Резервная копия ещё ни разу не создавалась успешно.";
                case BackupHealth.Stale:
                    var days = (int)(nowUtc - lastSuccessUtc.Value).TotalDays;
                    return $"Последняя успешная резервная копия сделана {days} дн. назад ({lastSuccessUtc.Value.ToLocalTime():dd.MM.yyyy HH:mm}).";
                default: return null;
            }
        }
    }

    /// <summary>Простой формат «ключ=значение» по строке (настройки и манифест копии).</summary>
    public static class IniText
    {
        public static Dictionary<string, string> Parse(string text)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(text)) return d;
            foreach (var raw in text.Replace("\r", "").Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                var i = line.IndexOf('=');
                if (i <= 0) continue;
                d[line.Substring(0, i).Trim()] = line.Substring(i + 1).Trim();
            }
            return d;
        }

        public static string Write(IEnumerable<KeyValuePair<string, string>> values) =>
            string.Join("\n", values.Where(v => v.Value != null).Select(v => v.Key + "=" + v.Value.Replace("\n", " ").Replace("\r", " "))) + "\n";
    }

    public class AppSettings
    {
        public const int DefaultMaxImageMb = 10;
        public string BackupFolder { get; set; }
        public DateTime? LastBackupUtc { get; set; }
        public int MaxImageMb { get; set; } = DefaultMaxImageMb;
        public long MaxImageBytes => MaxImageMb * 1024L * 1024L;

        public static AppSettings Parse(string text)
        {
            var d = IniText.Parse(text);
            var s = new AppSettings();
            if (d.TryGetValue("BackupFolder", out var f) && f.Length > 0) s.BackupFolder = f;
            if (d.TryGetValue("LastBackupUtc", out var l) && DateTime.TryParseExact(l, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)) s.LastBackupUtc = dt.ToUniversalTime();
            if (d.TryGetValue("MaxImageMb", out var m) && int.TryParse(m, NumberStyles.None, CultureInfo.InvariantCulture, out var mb) && mb >= 1 && mb <= 100) s.MaxImageMb = mb;
            return s;
        }

        public string ToText() => IniText.Write(new[]
        {
            new KeyValuePair<string, string>("BackupFolder", BackupFolder),
            new KeyValuePair<string, string>("LastBackupUtc", LastBackupUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)),
            new KeyValuePair<string, string>("MaxImageMb", MaxImageMb.ToString(CultureInfo.InvariantCulture))
        });
    }

    public static class RestoreGuard
    {
        /// <summary>Возвращает текст ошибки или null, если копию можно восстанавливать этой версией программы.</summary>
        public static string Check(int? backupSchemaVersion, int appLatestSchemaVersion)
        {
            if (!backupSchemaVersion.HasValue || backupSchemaVersion.Value <= 0) return "В копии не найдена версия схемы базы данных.";
            if (backupSchemaVersion.Value > appLatestSchemaVersion)
                return "Копия создана более новой версией программы. Установите актуальную версию Notiki kassa и повторите.";
            return null;
        }
    }
}
