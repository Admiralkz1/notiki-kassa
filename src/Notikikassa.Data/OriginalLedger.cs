using System;
using System.Data.SQLite;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Notikikassa.Core.Domain;

namespace Notikikassa.Data
{
    // The application already owns Global\Notikikassa.SingleInstance. This gate also
    // serializes restore, owner activation and dispatch across threads in that process.
    internal static class OriginalLedger
    {
        internal static readonly object Gate = new object();
        private static string Root(Db db) => db.DeviceKeys != null ? db.FilePath + ".test-ledger" : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Notikikassa", "ReceiptLedger", OutboxWriter.Sha256Hex(db.FilePath.ToUpperInvariant()));
        private static string Head(Db db) => Path.Combine(Root(db), "head");
        private static string Read(Db db)
        {
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(Head(db)), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }

        private static void Write(string path, string value)
        {
            var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser);
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(bytes, 0, bytes.Length);
            file.Flush(true);
        }

        private static void Publish(Db db, string value)
        {
            Directory.CreateDirectory(Root(db));
            var tmp = Path.Combine(Root(db), Path.GetRandomFileName());
            Write(tmp, value);
            if (File.Exists(Head(db))) File.Replace(tmp, Head(db), null);
            else File.Move(tmp, Head(db));
        }

        internal static void BeforeRestore(Db db)
        {
            ReceiptExchange.Invalidate();
            if (File.Exists(Head(db))) Publish(db, "restore");
        }

        private static string Get(SQLiteConnection c, string key) => Sql.Text(c, "SELECT value FROM app_meta WHERE key=@k", "@k", key);
        private static void Set(SQLiteConnection c, string key, string value)
        {
            using var cmd = Sql.Cmd(c, "INSERT INTO app_meta VALUES(@k,@v) ON CONFLICT(key) DO UPDATE SET value=@v", "@k", key, "@v", value);
            cmd.ExecuteNonQuery();
        }

        internal static void Activate(Db db, User user)
        {
            lock (Gate)
            {
                using var c = db.Open();
                using var tx = c.BeginTransaction();
                if (Sql.Scalar(c, "SELECT count(*) FROM users WHERE id=@i AND uid=@u AND is_active=1 AND role='owner'", "@i", user.Id, "@u", user.Uid) != 1)
                    throw new UnauthorizedAccessException();
                if (Get(c, "reconcile_required") == "1" || Get(c, "terminal_blocked") == "1" ||
                    (Get(c, "crm_device_public_id") != "" && (!ReceiptExchange.Active(c) ||
                    Sql.Scalar(c, "SELECT count(*) FROM receipt_sync WHERE state<>'confirmed'") != 0 ||
                    Sql.Scalar(c, "SELECT count(*) FROM receipt_print_outbox") != 0)))
                    throw new InvalidOperationException("Завершите сверку и обмен историей с CRM.");
                var meta = new AppMetaRepository(db);
                var device = new ReceiptDevice(meta);
                if (!device.MatchesDevice()) device.BindNewGeneration(c);
                var epoch = Guid.NewGuid().ToString("N");
                var head = OutboxWriter.Sha256Hex(Get(c,"database_id") + "|" + Get(c,"receipt_device_v1") + "|" + epoch);
                Publish(db, head);
                Set(c, "receipt_epoch", epoch);
                Set(c, "receipt_head", head);
                Set(c, "receipt_originals_suspended", "0");
                using (var cmd = Sql.Cmd(c, @"INSERT INTO audit_log(user_id,action,entity_type,created_at)
                    VALUES(@u,'receipt_epoch_started','terminal',@t)", "@u", user.Id, "@t", Db.Iso(DateTime.UtcNow)))
                    cmd.ExecuteNonQuery();
                tx.Commit();
            }
        }

        internal static bool Ready(Db db, SQLiteConnection c)
        {
            try
            {
                return Get(c, "receipt_originals_suspended") == "0" && Get(c, "reconcile_required") != "1"
                    && Get(c, "terminal_blocked") != "1" && Get(c,"receipt_head").Length == 64
                    && Read(db) == Get(c, "receipt_head") && new ReceiptDevice(new AppMetaRepository(db)).MatchesDevice();
            }
            catch (Exception e) when (e is IOException || e is CryptographicException || e is UnauthorizedAccessException)
            { return false; }
        }

        internal static Action Reserve(Db db, SQLiteConnection c, string uid, string id, Guid installation)
        {
            var epoch = Get(c,"receipt_epoch");
            if (!Ready(db,c) || epoch.Length != 32 ||
                !Get(c,"receipt_device_v1").StartsWith(installation.ToString("N") + ":", StringComparison.Ordinal) ||
                Sql.Scalar(c, "SELECT count(*) FROM receipt_epochs WHERE receipt_uid=@u AND epoch=@e", "@u", uid, "@e", epoch) != 1)
                throw new InvalidOperationException("Доступна только копия.");
            using (var cmd = Sql.Cmd(c, "INSERT INTO receipt_original_claims VALUES(@u,@i)", "@u", uid, "@i", id))
                cmd.ExecuteNonQuery();
            var old = Get(c,"receipt_head");
            var mark = string.Join("|", old, epoch, uid, id);
            var next = OutboxWriter.Sha256Hex(mark);
            Set(c,"receipt_head",next);
            return () =>
            {
                // Commit-first. Any interruption leaves a spent claim or mismatched heads, never a retry.
                if (Read(db) != old) throw new InvalidOperationException();
                Write(Path.Combine(Root(db), "receipt-" + OutboxWriter.Sha256Hex(uid)), mark);
                Write(Path.Combine(Root(db), "request-" + id), mark);
                Publish(db,next);
                using var check = db.Open();
                if (!Ready(db,check) || Get(check,"receipt_epoch") != epoch || Get(check,"receipt_head") != next)
                    throw new InvalidOperationException();
            };
        }
    }
}
