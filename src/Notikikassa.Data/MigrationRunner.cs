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

        /// <summary>Применяет недостающие миграции; каждая в своей транзакции. При ошибке откат, ранее применённые сохраняются.</summary>
        public int Migrate()
        {
            var current = CurrentVersion();
            using (var c = _db.Open())
            {
                foreach (var m in _migrations.Where(x => x.Key > current))
                {
                    // Миграция, пересоздающая таблицу (SQLite не умеет менять CHECK на месте), помечается первой строкой "-- no-fk":
                    // проверка внешних ключей отключается ДО транзакции (внутри транзакции PRAGMA не действует),
                    // перед COMMIT проверяется целостность связей, после — проверка включается обратно.
                    var noFk = m.Value.TrimStart().StartsWith("-- no-fk", StringComparison.OrdinalIgnoreCase);
                    if (noFk) Exec(c, "PRAGMA foreign_keys=OFF");
                    try
                    {
                        using (var tx = c.BeginTransaction())
                        {
                            try
                            {
                                Exec(c, m.Value);
                                if (noFk) EnsureNoForeignKeyViolations(c);
                                using (var cmd = c.CreateCommand())
                                {
                                    cmd.CommandText = "INSERT INTO schema_version(version, applied_at) VALUES(@v, @t)";
                                    cmd.Parameters.AddWithValue("@v", m.Key);
                                    cmd.Parameters.AddWithValue("@t", Db.Iso(DateTime.UtcNow));
                                    cmd.ExecuteNonQuery();
                                }
                                tx.Commit();
                            }
                            catch (Exception ex)
                            {
                                tx.Rollback();
                                throw new InvalidOperationException($"Ошибка миграции {m.Key}: {ex.Message}", ex);
                            }
                        }
                    }
                    finally
                    {
                        if (noFk) Exec(c, "PRAGMA foreign_keys=ON");
                    }
                }
            }
            return CurrentVersion();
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

        private static IEnumerable<KeyValuePair<int, string>> LoadEmbedded()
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
