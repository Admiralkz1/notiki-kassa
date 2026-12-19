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
using Notikikassa.Core.Sync;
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
        /// <summary>База уже заменена — программу нужно перезапустить, даже если остальные шаги дали предупреждения.</summary>
        public bool DatabaseReplaced { get; set; }
        public List<string> Warnings { get; } = new List<string>();
        public bool IsPartial => Warnings.Count > 0;
    }

    /// <summary>Что будет потеряно при восстановлении: показывается владельцу до подтверждения.</summary>
    public class RestorePreview
    {
        public DateTime? BackupCreatedUtc { get; set; }
        public long SalesAfter { get; set; }
        public long SalesAfterTotalMinor { get; set; }
        public long RefundsAfter { get; set; }
        public long MovementsAfter { get; set; }
        public long OpenShifts { get; set; }
        public bool CurrentUnreadable { get; set; }
    }

    public class BackupService
    {
        private const string DbEntry = "notiki-kassa.db";
        private const string ManifestEntry = "manifest.ini";
        private const string SettingsEntry = "settings.ini";
        private const string ImagesPrefix = "Images/Products/";

        private readonly AppPaths _paths; private readonly Db _db; private readonly SettingsStore _settings;
        private readonly MigrationRunner _migrations; private readonly IClock _clock; private readonly string _appVersion;

        private readonly IBoundDeviceKeyStore _binding;

        public BackupService(AppPaths paths, Db db, SettingsStore settings, MigrationRunner migrations, IClock clock, string appVersion,
            IBoundDeviceKeyStore binding = null)
        {
            _binding = binding;
            _paths = paths; _db = db; _settings = settings; _migrations = migrations; _clock = clock; _appVersion = appVersion;
        }

        // ================= создание =================
        private readonly object _operationGate = new object();

        public BackupResult Create(BackupKind kind)
        {
            lock (_operationGate) return CreateCore(kind);
        }

        private BackupResult CreateCore(BackupKind kind)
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
                    _settings.Update(current => current.LastBackupUtc = now);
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
        public void Validate(string zipPath) => Preview(zipPath);

        /// <summary>
        /// Проверяет копию и показывает, что будет потеряно: дата копии и операции текущей базы, совершённые после неё,
        /// а также открытые смены. Ничего не меняет.
        /// </summary>
        public RestorePreview Preview(string zipPath)
        {
            var work = Path.Combine(_paths.Temp, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                ExtractAndValidate(zipPath, work);
                var preview = new RestorePreview();
                var manifest = IniText.Parse(File.ReadAllText(Path.Combine(work, ManifestEntry), Encoding.UTF8));
                if (manifest.TryGetValue("CreatedUtc", out var created)
                    && DateTime.TryParse(created, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc))
                    preview.BackupCreatedUtc = utc;
                if (File.Exists(_paths.DbFile))
                {
                    try
                    {
                        using (var c = _db.Open())
                        {
                            var since = Db.Iso(preview.BackupCreatedUtc ?? DateTime.MinValue.ToUniversalTime());
                            preview.SalesAfter = Count(c, "SELECT COUNT(*) FROM sales WHERE created_at > @t", since);
                            preview.SalesAfterTotalMinor = Count(c, "SELECT COALESCE(SUM(total_minor),0) FROM sales WHERE created_at > @t", since);
                            preview.RefundsAfter = Count(c, "SELECT COUNT(*) FROM refunds WHERE created_at > @t", since);
                            preview.MovementsAfter = Count(c, "SELECT COUNT(*) FROM kassa_movements WHERE created_at > @t", since);
                            preview.OpenShifts = Count(c, "SELECT COUNT(*) FROM kassa_shifts WHERE status='open'", null);
                        }
                    }
                    catch (SQLiteException) { preview.CurrentUnreadable = true; } // текущая база повреждена — считать нечего
                }
                return preview;
            }
            finally { TryDeleteDirectory(work); }
        }

        private static long Count(SQLiteConnection c, string sql, string since)
        {
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = sql;
                if (since != null) cmd.Parameters.AddWithValue("@t", since);
                return Convert.ToInt64(cmd.ExecuteScalar());
            }
        }

        /// <summary>
        /// Восстановление: проверка копии → страховочная копия текущих данных → замена базы → фото → настройки.
        /// База заменяется атомарно (File.Replace): после сбоя на диске остаётся либо старая, либо новая база, но не «никакой».
        /// Если сбой случился ПОСЛЕ замены базы, исключение не бросается: результат помечается как частичный,
        /// и программу всё равно нужно перезапустить (база уже новая).
        /// После вызова приложение нужно перезапустить (миграции доведут старую схему до текущей при старте).
        /// </summary>
        public RestoreResult Restore(string zipPath, long? actorUserId = null)
        {
            lock (_operationGate) return RestoreCore(zipPath, actorUserId);
        }

        private RestoreResult RestoreCore(string zipPath, long? actorUserId)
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
                        foreach (var suffix in new[] { "-wal", "-shm" })
                            if (File.Exists(_paths.DbFile + suffix)) File.Copy(_paths.DbFile + suffix, aside + suffix, true);
                        result.SafetyBackupPath = aside;
                        result.Note = "Текущая база была повреждена; её файл сохранён отдельно.";
                    }
                }

                lock (OriginalLedger.Gate)
                {
                    OriginalLedger.BeforeRestore(_db);
                    ReplaceDatabase(newDb);
                }
                result.DatabaseReplaced = true;

                // Дальше база уже новая: любые ошибки — «восстановлено частично», а не «не выполнено».
                try { RestoreImages(work); }
                catch (Exception ex) { result.Warnings.Add("Фотографии товаров восстановлены не полностью: " + ex.Message); }
                try { RestoreSettings(work); }
                catch (Exception ex) { result.Warnings.Add("Настройки не восстановлены: " + ex.Message); }
                try { WriteRestoreAudit(actorUserId, zipPath); }
                catch (Exception ex) { result.Warnings.Add("Запись о восстановлении в журнал не сделана: " + ex.Message); }
                return result;
            }
            finally { TryDeleteDirectory(work); }
        }

        /// <summary>Имя подготовленного файла новой базы (виден при запуске, если восстановление прервалось до замены).</summary>
        public string StagedDbFile => _paths.DbFile + ".restore";

        private void ReplaceDatabase(string newDb)
        {
            var liveDevice = "";
            var liveDatabase = "";
            var liveUrl = "";
            var liveTerminal = "";
            if (File.Exists(_paths.DbFile))
            {
                try
                {
                    using (var live = _db.Open())
                    {
                        if (Sql.Scalar(live, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='app_meta'") != 0)
                        {
                            liveDevice = Meta(live, "crm_device_public_id");
                            liveDatabase = Meta(live, "database_id");
                            liveUrl = Meta(live, "crm_base_url");
                            liveTerminal = Meta(live, "terminal_code");
                        }
                    }
                }

                catch (SQLiteException ex) when (ex.ResultCode == SQLiteErrorCode.Corrupt || ex.ResultCode == SQLiteErrorCode.NotADb)
                {
                    // При аварийном восстановлении остаются внешний device.key и привязка архива.
                    // Нечитаемую базу уже сохранили рядом с её WAL.
                }
            }

            // 1) Сливаем журнал WAL текущей базы в основной файл: после замены старый -wal не должен лечь поверх новой базы,
            //    а удалять его без слияния нельзя — там могут быть последние операции (они уже есть и в страховочной копии).
            if (File.Exists(_paths.DbFile))
            {
                try
                {
                    using (var c = _db.Open())
                    using (var cmd = c.CreateCommand()) { cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)"; cmd.ExecuteScalar(); }
                }
                catch (SQLiteException) { /* повреждённая база: её файлы уже сохранены отдельно */ }
            }
            SQLiteConnection.ClearAllPools();
            GC.Collect(); GC.WaitForPendingFinalizers();

            // 2) Новая база рядом, целиком и с проверкой — до того как трогать текущую.
            var staged = StagedDbFile;
            File.Copy(newDb, staged, true);
            using (var c = new SQLiteConnection("Data Source=" + staged + ";Read Only=True"))
            {
                c.Open();
                if (!IntegrityOk(c)) throw new InvalidOperationException("Подготовленная копия базы не прошла проверку целостности. Текущие данные не изменены.");
            }
            SQLiteConnection.ClearAllPools();

            PrepareRestoreLocks(staged, liveDevice, liveDatabase, liveUrl, liveTerminal);

            // 3) Журналы старой базы после слияния пусты; удаляем их, чтобы они не применились к новой базе.
            foreach (var suffix in new[] { "-wal", "-shm" }) { var f = _paths.DbFile + suffix; if (File.Exists(f)) File.Delete(f); }

            // 4) Атомарная замена: File.Replace переименовывает на том же томе; старая база остаётся как .replaced до следующего восстановления.
            if (File.Exists(_paths.DbFile))
            {
                var replaced = _paths.DbFile + ".replaced";
                if (File.Exists(replaced)) File.Delete(replaced);
                File.Replace(staged, _paths.DbFile, replaced);
            }
            else File.Move(staged, _paths.DbFile);
        }

        /// <summary>
        /// Прерванное восстановление: рабочей базы нет, а подготовленная (.restore) есть и цела. Возвращает true, если файл можно
        /// безопасно поставить на место рабочей базы. Только проверка; замену делает CompleteInterruptedRestore.
        /// </summary>
        public bool HasValidStagedDatabase()
        {
            if (File.Exists(_paths.DbFile) || !File.Exists(StagedDbFile)) return false;
            try
            {
                using (var c = new SQLiteConnection("Data Source=" + StagedDbFile + ";Read Only=True"))
                { c.Open(); return IntegrityOk(c); }
            }
            catch (SQLiteException) { return false; }
            finally { SQLiteConnection.ClearAllPools(); }
        }

        public void CompleteInterruptedRestore()
        {
            lock (OriginalLedger.Gate)
            {
                OriginalLedger.BeforeRestore(_db);
                CompleteStaged();
            }
        }

        private void CompleteStaged()
        {
            if (!HasValidStagedDatabase()) throw new ValidationException("Подготовленная база не найдена или повреждена.");
            PrepareRestoreLocks(StagedDbFile);
            File.Move(StagedDbFile, _paths.DbFile);
        }

        // Записываем запрет до замены, независимо от регистрации и последующей записи аудита.
        // Перемещается только основной файл, поэтому изменения нельзя оставлять в WAL.
        private static string Meta(SQLiteConnection c, string key) =>
            Sql.Text(c, "SELECT value FROM app_meta WHERE key=@key", "@key", key);

        private void PrepareRestoreLocks(string staged, string liveDevice = "", string liveDatabase = "", string liveUrl = "", string liveTerminal = "")
        {
            var options = new SQLiteConnectionStringBuilder { DataSource = staged, FailIfMissing = true, Pooling = false };
            using (var c = new SQLiteConnection(options.ConnectionString))
            {
                c.Open();
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "SELECT COALESCE(MAX(version),0) FROM schema_version";
                    var version = Convert.ToInt64(cmd.ExecuteScalar());
                    var device = version >= 7 ? Meta(c, "crm_device_public_id") : "";
                    var database = version >= 7 ? Meta(c, "database_id") : "";
                    var url = version >= 7 ? Meta(c, "crm_base_url") : "";
                    var terminal = version >= 7 ? Meta(c, "terminal_code") : "";
                    var sameLive = liveDevice != "" && liveDevice == device && liveDatabase == database &&
                        liveUrl == url && liveTerminal == terminal;
                    // Без прежней БД единственный источник привязки — защищённый ключ, не сам архив.
                    var keyPresent = File.Exists(_paths.DeviceKeyFile);
                    var matches = _binding?.Matches(device, database, url, terminal);
                    if ((liveDevice != "" && !sameLive) ||
                        (device == "" && keyPresent) ||
                        (device != "" && !sameLive && matches != true) ||
                        (keyPresent && (_binding == null || matches == false)))
                        throw new ValidationException("Привязка кассы в копии отсутствует или отличается. Требуется перепривязка владельцем.");

                    // До 016 оригиналы блокирует сама миграция. Сверка нужна и старым подключённым кассам.
                    if (version < 16 && device == "") return;
                    cmd.CommandText = "PRAGMA journal_mode=DELETE";
                    if (!string.Equals(Convert.ToString(cmd.ExecuteScalar()), "delete", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Не удалось подготовить журнал восстановленной базы.");
                    cmd.CommandText = "PRAGMA synchronous=FULL";
                    cmd.ExecuteNonQuery();
                    var locks = new List<string>();
                    if (version >= 16) locks.Add("receipt_originals_suspended");
                    if (device != "") locks.Add("reconcile_required");
                    foreach (var key in locks)
                        using (var write = Sql.Cmd(c, "INSERT INTO app_meta(key,value) VALUES(@key,'1') ON CONFLICT(key) DO UPDATE SET value='1'", "@key", key))
                            write.ExecuteNonQuery();
                    foreach (var key in locks)
                        if (Meta(c, key) != "1")
                            throw new InvalidOperationException("Не удалось установить блокировку восстановления: " + key);
                }
            }
        }

        private void WriteRestoreAudit(long? actorUserId, string zipPath)
        {
            // Восстановленная база может быть старой схемы, но audit_log есть с первой миграции и колонки не менялись.
            using (var c = _db.Open())
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO audit_log(user_id,action,entity_type,entity_id,created_at) VALUES(NULL,'backup_restored','backup',NULL,@c)";
                cmd.Parameters.AddWithValue("@c", Db.Iso(_clock.UtcNow));
                cmd.ExecuteNonQuery();
            }
            SQLiteConnection.ClearAllPools();
        }

        private void RestoreImages(string workDir)
        {
            // Фото готовятся в отдельной папке и подменяются целиком: при ошибке копирования текущие фото не удаляются.
            var src = Path.Combine(workDir, "Images", "Products");
            var target = _paths.ProductImages;
            var parent = Path.GetDirectoryName(target);
            var fresh = target + ".new"; var old = target + ".old";
            if (Directory.Exists(fresh)) Directory.Delete(fresh, true);
            Directory.CreateDirectory(fresh);
            if (Directory.Exists(src))
                foreach (var f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(fresh, Path.GetFileName(f)), true);
            Directory.CreateDirectory(parent);
            if (Directory.Exists(old)) Directory.Delete(old, true);
            if (Directory.Exists(target)) Directory.Move(target, old);
            Directory.Move(fresh, target);
            try { if (Directory.Exists(old)) Directory.Delete(old, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private void RestoreSettings(string workDir)
        {
            var file = Path.Combine(workDir, SettingsEntry);
            if (!File.Exists(file)) return;
            // Папка копий и время последней копии относятся к этому компьютеру и не затираются.
            var restored = AppSettings.Parse(File.ReadAllText(file, Encoding.UTF8));
            _settings.Update(current => current.MaxImageMb = restored.MaxImageMb);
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
