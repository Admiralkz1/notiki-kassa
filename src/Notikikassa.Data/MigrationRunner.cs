using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

namespace Notikikassa.Data
{
    public class MigrationRunner
    {
        private readonly Db _db;
        private readonly IList<KeyValuePair<int, string>> _migrations;

        public MigrationRunner(Db db) : this(db, LoadEmbedded()) { }

        public MigrationRunner(Db db, IEnumerable<KeyValuePair<int, string>> migrations)
        {
            _db = db;
            _migrations = migrations.OrderBy(m => m.Key).ToList();
        }

        /// <summary>Максимальная версия схемы, известная этой сборке программы.</summary>
        public int LatestVersion => _migrations.Count == 0 ? 0 : _migrations[_migrations.Count - 1].Key;

        public int PendingCount()
        {
            var current = CurrentVersion();
            return _migrations.Count(m => m.Key > current);
        }

        public int CurrentVersion()
        {
            using (var c = _db.Open())
            {
                Exec(c, "CREATE TABLE IF NOT EXISTS schema_version (version INTEGER PRIMARY KEY, applied_at TEXT NOT NULL)");
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "SELECT COALESCE(MAX(version),0) FROM schema_version";
                    return Convert.ToInt32(cmd.ExecuteScalar());
                }
            }
        }

        /// <summary>Применяет недостающие миграции; для схем 7 и 8 проверяет сохранность истории до фиксации пакета.</summary>
        public int Migrate()
        {
            var current = CurrentVersion();
            using (var c = _db.Open())
            {
                var pending = _migrations.Where(m => m.Key > current).ToArray();
                // Ноябрьская автономная база обновляется до проверенной схемы одним пакетом.
                // При сбое не оставляем магазин на промежуточной версии.
                if ((current == 7 || current == 8) && pending.Length > 0)
                {
                    var legacy = pending.Where(m => m.Key <= 22).ToArray();
                    if (legacy.Length > 0) Apply(c, legacy, true);
                    pending = pending.Where(m => m.Key > 22).ToArray();
                }
                foreach (var migration in pending) Apply(c, new[] { migration }, false);
            }
            return CurrentVersion();
        }

        private static void Apply(System.Data.SQLite.SQLiteConnection c, KeyValuePair<int, string>[] batch, bool legacy)
        {
            var noFk = batch.Any(m => m.Value.TrimStart().StartsWith("-- no-fk", StringComparison.OrdinalIgnoreCase));
            if (noFk) Exec(c, "PRAGMA foreign_keys=OFF");
            int version = batch[0].Key;
            try
            {
                using (var tx = c.BeginTransaction())
                {
                    var snapshot = legacy ? Snapshot(c) : null;
                    foreach (var m in batch)
                    {
                        version = m.Key;
                        Exec(c, m.Value);
                        using (var cmd = c.CreateCommand())
                        {
                            cmd.CommandText = "INSERT INTO schema_version(version, applied_at) VALUES(@v, @t)";
                            cmd.Parameters.AddWithValue("@v", version);
                            cmd.Parameters.AddWithValue("@t", Db.Iso(DateTime.UtcNow));
                            cmd.ExecuteNonQuery();
                        }
                    }
                    if (legacy || noFk) EnsureNoForeignKeyViolations(c);
                    if (legacy) Verify(c, snapshot);
                    tx.Commit();
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Ошибка миграции {version}: {ex.Message}", ex);
            }
            finally
            {
                if (noFk) Exec(c, "PRAGMA foreign_keys=ON");
            }
        }

        // Compare original columns only, including IDs, monetary values and line snapshots.
        private static Dictionary<string, string> Snapshot(System.Data.SQLite.SQLiteConnection c)
        {
            var tables = new Dictionary<string, string>();
            foreach (var table in new[] { "sales", "sale_items", "refunds", "refund_items", "catalog_items",
                "categories", "kassa_shifts", "kassa_movements" })
            {
                var columns = new List<string>();
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = $"PRAGMA table_info({table})";
                    using (var reader = cmd.ExecuteReader())
                        while (reader.Read()) columns.Add("[" + reader.GetString(1).Replace("]", "]]") + "]");
                }
                tables[table] = string.Join(",", columns);
                Exec(c, $"CREATE TEMP TABLE old_{table} AS SELECT * FROM {table}");
            }
            return tables;
        }

        private static void Verify(System.Data.SQLite.SQLiteConnection c, Dictionary<string, string> tables)
        {
            foreach (var pair in tables)
            {
                using (var cmd = c.CreateCommand())
                {
                    var table = pair.Key;
                    cmd.CommandText = $@"SELECT (SELECT COUNT(*) FROM old_{table}) <> (SELECT COUNT(*) FROM {table})
                        OR EXISTS(SELECT * FROM old_{table} EXCEPT SELECT {pair.Value} FROM {table})";
                    if (Convert.ToInt32(cmd.ExecuteScalar()) != 0)
                        throw new InvalidOperationException($"При сверке данных обнаружено расхождение ({table}). Обновление отменено.");
                    Exec(c, $"DROP TABLE temp.old_{table}");
                }
            }
        }

        private static void EnsureNoForeignKeyViolations(System.Data.SQLite.SQLiteConnection c)
        {
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "PRAGMA foreign_key_check";
                using (var r = cmd.ExecuteReader())
                    if (r.Read()) throw new InvalidOperationException("после миграции нарушены связи между таблицами (внешние ключи)");
            }
        }

        public bool IntegrityOk()
        {
            using (var c = _db.Open())
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "PRAGMA integrity_check";
                return (string)cmd.ExecuteScalar() == "ok";
            }
        }

        private static void Exec(System.Data.SQLite.SQLiteConnection c, string sql)
        {
            using (var cmd = c.CreateCommand()) { cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
        }

        internal static IEnumerable<KeyValuePair<int, string>> LoadEmbedded()
        {
            var asm = Assembly.GetExecutingAssembly();
            foreach (var name in asm.GetManifestResourceNames().Where(n => n.EndsWith(".sql")))
            {
                var m = Regex.Match(name, @"(\d{3})_[^.]*\.sql$");
                if (!m.Success) continue;
                using (var s = asm.GetManifestResourceStream(name))
                using (var r = new StreamReader(s))
                    yield return new KeyValuePair<int, string>(int.Parse(m.Groups[1].Value), r.ReadToEnd());
            }
        }
    }
}
