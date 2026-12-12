using System;
using System.Data.SQLite;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Notikikassa.Data.Tests")]

namespace Notikikassa.Data
{
    public class Db
    {
        private readonly string _connectionString;
        internal ReceiptDevice.IKeys DeviceKeys { get; set; }
        internal string FilePath { get; }
        public Db(string dbFile)
        {
            FilePath = System.IO.Path.GetFullPath(dbFile);
            _connectionString = new SQLiteConnectionStringBuilder
            {
                DataSource = dbFile,
                ForeignKeys = true,
                JournalMode = SQLiteJournalModeEnum.Wal,
                SyncMode = SynchronizationModes.Full,
                DefaultTimeout = 15
            }.ConnectionString;
        }

        public SQLiteConnection Open()
        {
            var c = new SQLiteConnection(_connectionString);
            c.Open();
            return c;
        }

        // ---- helpers для репозиториев ----
        public static string Iso(DateTime utc) => utc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
        public static DateTime ParseIso(object v) => DateTime.Parse((string)v, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
        public static object Db_(object v) => v ?? DBNull.Value;
        public static string Str(object v) => v == null || v is DBNull ? null : (string)v;
    }
}
