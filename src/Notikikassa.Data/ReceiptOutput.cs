using System;
using System.Data.SQLite;
using System.Security.Cryptography;
using System.Text;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;

namespace Notikikassa.Data
{
    public sealed partial class ReceiptPreview
    {
        // The desktop calls this once, after acquiring its global single-instance mutex.
        public void RecoverInterruptedOutput()
        {
            using var c = _db.Open();
            using var tx = c.BeginTransaction();
            var pending = new System.Collections.Generic.List<string>();
            using (var cmd = Sql.Cmd(c, @"SELECT r.request_uid FROM receipt_print_requests r
                LEFT JOIN receipt_print_results f ON f.request_uid=r.request_uid WHERE f.request_uid IS NULL"))
            using (var reader = cmd.ExecuteReader())
                while (reader.Read()) pending.Add(reader.GetString(0));
            foreach (var id in pending)
            {
                using var result = Sql.Cmd(c, @"INSERT INTO receipt_print_results(request_uid,finished_at,outcome,error_code)
                    VALUES(@id,@t,'unknown','interrupted')", "@id", id, "@t", Db.Iso(DateTime.UtcNow));
                result.ExecuteNonQuery();
                Queue(c, id, "result");
            }
            tx.Commit();
        }

        public void ActivateFutureOriginals(User owner) => OriginalLedger.Activate(_db, owner);

        public string OutputOriginal(User actor, string uid, Guid request, Guid installation, int width, Action<string> submit)
        {
            lock (OriginalLedger.Gate) return Output(actor, uid, request, installation, width, false, true, submit);
        }

        // Callback receives a freshly authorized snapshot after commit, once per request.
        public string OutputCopy(User actor, string uid, Guid request, Guid installation, int width, bool pdf, Action<string> submit)
            => Output(actor, uid, request, installation, width, pdf, false, submit);

        private string Output(User actor, string uid, Guid request, Guid installation, int width, bool pdf, bool original, Action<string> submit)
        {
            Action commitExternal = null;
            if (submit == null || width != 58 && width != 80 || installation == Guid.Empty || request.ToString("D")[14] != '4')
                throw new ArgumentException();
            var id = request.ToString("D");
            var kind = original ? "original" : pdf ? "pdf" : "copy";
            string text;
            using (var c = _db.Open())
            using (var tx = c.BeginTransaction(System.Data.IsolationLevel.Serializable))
            {
                var current = new UserRepository(_db).GetById(actor.Id);
                if (current == null || !current.IsActive || current.Uid != actor.Uid) throw new UnauthorizedAccessException();
                Permissions.Require(current, Permission.ViewOwnSales);
                var snapshot = Sql.Text(c, @"SELECT d.snapshot_json FROM receipt_documents d JOIN sales s ON s.id=d.sale_id
                    WHERE d.receipt_uid=@u AND (s.cashier_id=@a OR @all=1)", "@u", uid, "@a", current.Id,
                    "@all", Permissions.Has(current, Permission.ViewAllSales) ? 1 : 0);
                if (snapshot == "") throw new UnauthorizedAccessException();
                string hash;
                using (var sha = SHA256.Create())
                    hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(
                        string.Join("|", uid, current.Uid, installation.ToString("D"), pdf ? "pdf" : "wpf", width.ToString(), kind))))
                        .Replace("-", "").ToLowerInvariant();
                var existing = Sql.Text(c, "SELECT intent_hash FROM receipt_print_requests WHERE request_uid=@i", "@i", id);
                if (existing != "")
                {
                    if (existing != hash) throw new InvalidOperationException("Запрос уже использован с другими параметрами.");
                    return Sql.Text(c, "SELECT COALESCE((SELECT outcome FROM receipt_print_results WHERE request_uid=@i),'reserved')", "@i", id);
                }
                using var reader = new Newtonsoft.Json.JsonTextReader(new System.IO.StringReader(snapshot))
                    { DateParseHandling = Newtonsoft.Json.DateParseHandling.None };
                var doc = Newtonsoft.Json.Linq.JObject.Load(reader);
                if (original && (bool)doc["historical"]) throw new InvalidOperationException("Исторический чек доступен только как копия.");
                text = Render(doc, false);
                using (var cmd = Sql.Cmd(c, @"INSERT INTO receipt_print_requests
                    (request_uid,receipt_uid,actor_uid,installation_uid,issuer,channel,width_mm,requested_at,intent_hash,kind)
                    VALUES(@i,@u,@a,@d,'kassa',@c,@w,@t,@h,@k)", "@i", id, "@u", uid, "@a", current.Uid,
                    "@d", installation.ToString("D"), "@c", pdf ? "pdf" : "wpf", "@w", width,
                    "@t", Db.Iso(DateTime.UtcNow), "@h", hash, "@k", kind)) cmd.ExecuteNonQuery();
                if (original) commitExternal = OriginalLedger.Reserve(_db, c, uid, id, installation);
                Queue(c, id, "requested");
                tx.Commit();
            }
            try { commitExternal?.Invoke(); }
            catch { Finish(id, "failed", "binding_error"); throw; }
            try { submit(text); }
            catch (OperationCanceledException) { Finish(id, "cancelled", null); throw; }
            catch { Finish(id, "failed", pdf ? "file_error" : "driver_error"); throw; }
            Finish(id, "submitted", null);
            return "submitted";
        }

        private static void Queue(SQLiteConnection c, string id, string phase)
        {
            using (var cmd = Sql.Cmd(c, "INSERT INTO receipt_print_outbox(event_uid,request_uid,phase) VALUES(@e,@i,@p)",
                "@e", Guid.NewGuid().ToString("D"), "@i", id, "@p", phase)) cmd.ExecuteNonQuery();
        }

        private void Finish(string id, string outcome, string error)
        {
            using var c = _db.Open();
            using var tx = c.BeginTransaction();
            using (var cmd = Sql.Cmd(c, "INSERT INTO receipt_print_results VALUES(@i,@t,@o,@e)",
                "@i", id, "@t", Db.Iso(DateTime.UtcNow), "@o", outcome, "@e", error)) cmd.ExecuteNonQuery();
            Queue(c, id, "result");
            tx.Commit();
        }
    }
}
