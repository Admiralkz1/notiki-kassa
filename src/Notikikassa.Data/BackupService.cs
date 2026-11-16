using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Notikikassa.Core;
using Notikikassa.Core.Backup;
using Notikikassa.Core.Services;

namespace Notikikassa.Data
{
    public class BackupResult
    {
        public string LocalPath { get; set; }
        public string ExternalPath { get; set; }
        /// <summary>Заполнено, если внешняя папка задана, но копия туда не попала.</summary>
        public string ExternalError { get; set; }
        public bool ExternalConfigured { get; set; }
        /// <summary>Успех — только если сохранено везде, где настроено. Локальная копия при ошибке внешней остаётся, но успехом не объявляется.</summary>
        public bool FullSuccess => ExternalError == null;
    }

    public class RestoreResult
    {
        public string SafetyBackupPath { get; set; }
        public string Note { get; set; }
    }

    public class BackupService
    {
        private const string DbEntry = "notiki-kassa.db";
        private const string ManifestEntry = "manifest.ini";
        private const string SettingsEntry = "settings.ini";
        private const string ImagesPrefix = "Images/Products/";

        private readonly AppPaths _paths; private readonly Db _db; private readonly SettingsStore _settings;
        private readonly MigrationRunner _migrations; private readonly IClock _clock; private readonly string _appVersion;

        public BackupService(AppPaths paths, Db db, SettingsStore settings, MigrationRunner migrations, IClock clock, string appVersion)
        {
            _paths = paths; _db = db; _settings = settings; _migrations = migrations; _clock = clock; _appVersion = appVersion;
        }

        // ================= создание =================
        public BackupResult Create(BackupKind kind)
        {
            Directory.CreateDirectory(_paths.Backups); Directory.CreateDirectory(_paths.Temp);
            var work = Path.Combine(_paths.Temp, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                var now = _clock.UtcNow;
                var snapshot = Path.Combine(work, DbEntry);
                SnapshotDatabase(snapshot);

                var finalName = BackupNaming.Build(kind, now);
                var tmpZip = Path.Combine(work, finalName + ".tmp");
                WriteArchive(tmpZip, snapshot, kind, now);

                var local = Path.Combine(_paths.Backups, finalName);
                if (File.Exists(local)) File.Delete(local);
                File.Move(tmpZip, local); // из Temp в Backups: целиком или никак

                var result = new BackupResult { LocalPath = local };
                var settings = _settings.Load();
                if (!string.IsNullOrWhiteSpace(settings.BackupFolder))
                {
                    result.ExternalConfigured = true;
                    try
                    {
                        if (!Directory.Exists(settings.BackupFolder))
                            throw new DirectoryNotFoundException("Папка резервных копий недоступна (носитель не подключён?): " + settings.BackupFolder);
                        var ext = Path.Combine(settings.BackupFolder, finalName);
                        File.Copy(local, ext, true);
                        if (new FileInfo(ext).Length != new FileInfo(local).Length) throw new IOException("Копия во внешней папке записана не полностью.");
                        result.ExternalPath = ext;
                    }
                    catch (Exception ex) { result.ExternalError = ex.Message; }
                }

                if (result.FullSuccess && kind != BackupKind.PreRestore)
                {
                    settings.LastBackupUtc = now; _settings.Save(settings);
                }
                ApplyRetention(_paths.Backups);
                if (result.ExternalPath != null) ApplyRetention(settings.BackupFolder);
                return result;
            }
            finally { TryDeleteDirectory(work); }
        }

        private void SnapshotDatabase(string destFile)
        {
            // Online Backup API: корректно работает при включённом WAL и открытой базе.
            using (var src = _db.Open())
            using (var dst = new SQLiteConnection("Data Source=" + destFile))
            {
                dst.Open();
                src.BackupDatabase(dst, "main", "main", -1, null, 0);
                using (var cmd = dst.CreateCommand()) { cmd.CommandText = "PRAGMA journal_mode=DELETE"; cmd.ExecuteNonQuery(); }
                if (!IntegrityOk(dst)) throw new InvalidOperationException("Проверка целостности снимка базы не пройдена. Копия не создана.");
            }
            SQLiteConnection.ClearAllPools();
        }

        private void WriteArchive(string zipPath, string snapshotDb, BackupKind kind, DateTime now)
        {
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(snapshotDb, DbEntry, CompressionLevel.Optimal);
                var manifest = IniText.Write(new[]
                {
                    new KeyValuePair<string, string>("Format", "1"),
                    new KeyValuePair<string, string>("AppVersion", _appVersion),
                    new KeyValuePair<string, string>("SchemaVersion", _migrations.CurrentVersion().ToString(CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>("CreatedUtc", now.ToString("O", CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>("Kind", kind.ToString())
                });
                AddText(zip, ManifestEntry, manifest);
                if (File.Exists(_paths.SettingsFile)) zip.CreateEntryFromFile(_paths.SettingsFile, SettingsEntry, CompressionLevel.Optimal);
                if (Directory.Exists(_paths.ProductImages))
                    foreach (var f in Directory.GetFiles(_paths.ProductImages))
                        zip.CreateEntryFromFile(f, ImagesPrefix + Path.GetFileName(f), CompressionLevel.NoCompression);
            }
        }

        private static void AddText(ZipArchive zip, string name, string text)
        {
            var e = zip.CreateEntry(name);
            using (var w = new StreamWriter(e.Open(), new UTF8Encoding(false))) w.Write(text);
        }

        // ================= список и ротация =================
        public IList<BackupFile> List()
        {
            return ListIn(_paths.Backups).OrderByDescending(f => f.CreatedUtc).ToList();
        }

        private static IEnumerable<BackupFile> ListIn(string dir)
        {
            if (!Directory.Exists(dir)) yield break;
            foreach (var path in Directory.GetFiles(dir, "*.zip"))
                if (BackupNaming.TryParse(path, new FileInfo(path).Length, out var f)) yield return f;
        }

        private static void ApplyRetention(string dir)
        {
            try
            {
                foreach (var f in BackupRetention.SelectToDelete(ListIn(dir).ToList()))
                    try { File.Delete(Path.Combine(dir, f.FileName)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            catch (IOException) { }
        }

        // ================= проверка и восстановление =================
        /// <summary>Распаковывает и проверяет копию. Бросает ValidationException с понятным текстом.</summary>
        private string ExtractAndValidate(string zipPath, string workDir)
        {
            if (!File.Exists(zipPath)) throw new ValidationException("Файл резервной копии не найден.");
            try
            {
                using (var zip = ZipFile.OpenRead(zipPath))
                {
                    foreach (var e in zip.Entries)
                    {
                        if (e.FullName.EndsWith("/")) continue;
                        var target = Path.GetFullPath(Path.Combine(workDir, e.FullName.Replace('/', Path.DirectorySeparatorChar)));
                        if (!target.StartsWith(Path.GetFullPath(workDir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                            throw new ValidationException("Архив содержит недопустимые пути и не может быть восстановлен.");
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        e.ExtractToFile(target, true);
                    }
                }
            }
            catch (InvalidDataException) { throw new ValidationException("Файл не является корректной резервной копией (архив повреждён)."); }

            var db = Path.Combine(workDir, DbEntry);
            var manifest = Path.Combine(workDir, ManifestEntry);
            if (!File.Exists(db) || !File.Exists(manifest)) throw new ValidationException("Это не резервная копия Notiki kassa: нет базы данных или манифеста.");

            int? schema = null;
            try
            {
                using (var c = new SQLiteConnection("Data Source=" + db + ";Read Only=True"))
                {
                    c.Open();
                    if (!IntegrityOk(c)) throw new ValidationException("База данных в копии повреждена (проверка целостности не пройдена).");
                    using (var cmd = c.CreateCommand())
                    {
                        cmd.CommandText = "SELECT COALESCE(MAX(version),0) FROM schema_version";
                        schema = Convert.ToInt32(cmd.ExecuteScalar());
                    }
                }
            }
            catch (SQLiteException) { throw new ValidationException("База данных в копии повреждена или имеет неизвестный формат."); }
            finally { SQLiteConnection.ClearAllPools(); }

            var err = RestoreGuard.Check(schema, _migrations.LatestVersion);
            if (err != null) throw new ValidationException(err);
            return db;
        }

        /// <summary>Только проверка копии (без изменений), например перед показом подтверждения.</summary>
        public void Validate(string zipPath)
        {
            var work = Path.Combine(_paths.Temp, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try { ExtractAndValidate(zipPath, work); } finally { TryDeleteDirectory(work); }
        }

        /// <summary>
        /// Восстановление: проверка копии → страховочная копия текущих данных → замена базы и фото.
        /// После вызова приложение нужно перезапустить (миграции доведут старую схему до текущей при старте).
        /// </summary>
        public RestoreResult Restore(string zipPath)
        {
            Directory.CreateDirectory(_paths.Temp);
            var work = Path.Combine(_paths.Temp, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                var newDb = ExtractAndValidate(zipPath, work); // до любых изменений текущих данных
                var result = new RestoreResult();

                if (File.Exists(_paths.DbFile))
                {
                    try { result.SafetyBackupPath = Create(BackupKind.PreRestore).LocalPath; }
                    catch (Exception)
                    {
                        // Текущая база повреждена и снимок невозможен: сохраняем сам файл рядом, ничего не удаляем.
                        Directory.CreateDirectory(_paths.Backups);
                        var aside = Path.Combine(_paths.Backups, "corrupt_" + _clock.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".db");
                        SQLiteConnection.ClearAllPools();
                        File.Copy(_paths.DbFile, aside, true);
                        result.SafetyBackupPath = aside;
                        result.Note = "Текущая база была повреждена; её файл сохранён отдельно.";
                    }
                }

                SQLiteConnection.ClearAllPools();
                GC.Collect(); GC.WaitForPendingFinalizers();
                var staged = _paths.DbFile + ".restore";
                File.Copy(newDb, staged, true);
                foreach (var suffix in new[] { "-wal", "-shm" }) { var f = _paths.DbFile + suffix; if (File.Exists(f)) File.Delete(f); }
                if (File.Exists(_paths.DbFile)) File.Delete(_paths.DbFile);
                File.Move(staged, _paths.DbFile);

                RestoreImages(work);
                RestoreSettings(work);
                return result;
            }
            finally { TryDeleteDirectory(work); }
        }

        private void RestoreImages(string workDir)
        {
            var src = Path.Combine(workDir, "Images", "Products");
            Directory.CreateDirectory(_paths.ProductImages);
            foreach (var f in Directory.GetFiles(_paths.ProductImages)) File.Delete(f);
            if (Directory.Exists(src))
                foreach (var f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(_paths.ProductImages, Path.GetFileName(f)), true);
        }

        private void RestoreSettings(string workDir)
        {
            var file = Path.Combine(workDir, SettingsEntry);
            if (!File.Exists(file)) return;
            // Папка копий и время последней копии относятся к этому компьютеру и не затираются.
            var current = _settings.Load(); var restored = AppSettings.Parse(File.ReadAllText(file, Encoding.UTF8));
            restored.BackupFolder = current.BackupFolder; restored.LastBackupUtc = current.LastBackupUtc;
            _settings.Save(restored);
        }

        // ================= helpers =================
        private static bool IntegrityOk(SQLiteConnection c)
        {
            using (var cmd = c.CreateCommand()) { cmd.CommandText = "PRAGMA integrity_check"; return (string)cmd.ExecuteScalar() == "ok"; }
        }

        private static void TryDeleteDirectory(string dir)
        {
            try { SQLiteConnection.ClearAllPools(); if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
