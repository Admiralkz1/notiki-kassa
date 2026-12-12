using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Notikikassa.Core.Sync;

namespace Notikikassa.Data
{
    public sealed class ReceiptExchange
    {
        private readonly Db _db;
        private readonly IReceiptTransport _api;
        // Never restored from SQLite or retained across application restarts.
        private static volatile string _binding;
        public static void Invalidate() => _binding = null;

        public ReceiptExchange(Db db, IReceiptTransport api) { _db = db; _api = api; }

        private static string Binding(SQLiteConnection c)
        {
            string Get(string key) => Sql.Text(c, "SELECT value FROM app_meta WHERE key=@k", "@k", key);
            return string.Join("\n", Get("crm_base_url"), Get("database_id"), Get("terminal_code"), Get("crm_device_public_id"));
        }

        internal static bool Active(SQLiteConnection c) => _binding != null && _binding == Binding(c);

        internal static JObject Metadata(SQLiteConnection c, string uid)
        {
            var raw = Sql.Text(c, "SELECT snapshot_json FROM receipt_documents WHERE receipt_uid=@r", "@r", uid);
            using var reader = new JsonTextReader(new System.IO.StringReader(raw)) { DateParseHandling = DateParseHandling.None };
            var doc = JObject.Load(reader);
            var result = new JObject();
            foreach (var key in new[] { "version", "template_version", "currency", "receipt_uid", "number", "created_at", "original_receipt_uid" })
                if (doc[key] != null) result[key] = doc[key];
            void Optional(JObject source, JObject target, string key, int max)
            {
                var value = (string)source[key];
                if (!string.IsNullOrWhiteSpace(value) && value.Length <= max && !value.Any(ch => ch < 32 || ch == '<' || ch == '>'))
                    target[key] = value;
            }
            Optional(doc, result, "operator_name", 255);
            Optional(doc, result, "branch_name", 255);
            Optional(doc, result, "terminal_code", 64);
            if (doc["refund_uid"] == null && doc["items"] is JArray items && items.Count <= 500)
            {
                var lines = new JArray();
                foreach (JObject item in items)
                {
                    var line = new JObject { ["item_uid"] = item["item_uid"] };
                    Optional(item, line, "barcode", 100);
                    Optional(item, line, "category", 255);
                    if (line.Count > 1) lines.Add(line);
                }
                if (lines.Count > 0) result["lines"] = lines;
            }
            return result;
        }

        private sealed class Pending
        {
            public string Uid, Event, Entity, Hash;
            public bool Attach;
        }

        public string Sync(SyncCredentials cred)
        {
            _binding = null;
            const string unavailable = "Чек сохранён локально, CRM не подтвердила поддержку.";
            try
            {
                if (!_api.SupportsReceipts(cred)) return unavailable;
                var pending = new List<Pending>();
                using (var c = _db.Open())
                {
                    var binding = Binding(c);
                    if (!binding.StartsWith(string.Join("\n", cred.BaseUrl, cred.DatabaseId, cred.TerminalCode, ""), StringComparison.Ordinal))
                        return unavailable;
                    _binding = binding;
                    using var cmd = Sql.Cmd(c, @"SELECT receipt_uid,event_uid,entity_uid,payload_sha256,extended FROM receipt_sync
                        WHERE state='acked' ORDER BY checked_at, rowid LIMIT 10");
                    using var r = cmd.ExecuteReader();
                    while (r.Read()) pending.Add(new Pending { Uid = r.GetString(0), Event = r.GetString(1), Entity = r.GetString(2),
                        Hash = r.GetString(3), Attach = r.GetInt32(4) == 0 });
                }
                if (pending.Count == 0) return null;
                var response = JObject.Parse(_api.ReceiptStatus(cred, pending.Select(p => p.Uid).ToArray()));
                if (!(response["receipts"] is JArray receipts)) return unavailable;
                foreach (var p in pending)
                {
                    var matches = receipts.OfType<JObject>().Where(r => JToken.DeepEquals(r["receipt_uid"], new JValue(p.Uid))).ToList();
                    if (matches.Count != 1) continue;
                    var row = matches[0];
                    var state = row["state"]?.ToString();
                    Mark(p.Uid, "acked");
                    if (state == "pending_dependency") continue;
                    if (state == "rejected") { Mark(p.Uid, "rejected"); continue; }
                    if (p.Attach && (state == "confirmed" || state == "review" || state == "unknown"))
                    {
                        string metadata;
                        using (var c = _db.Open()) metadata = Metadata(c, p.Uid).ToString(Formatting.None);
                        if (!_api.AttachReceipt(cred, p.Event, p.Entity, p.Hash, metadata)) continue;
                    }
                    if (state == "confirmed" && row["assemblies"] is JArray parts)
                    {
                        if (parts.Any(a => !(a is JObject) || a["state"]?.ToString() == "pending")) continue;
                        Mark(p.Uid, parts.Any(a => a["state"]?.ToString() != "confirmed") ? "review" : "confirmed", parts.ToString(Formatting.None));
                    }
                    else if (!p.Attach && state == "review") Mark(p.Uid, "review");
                }
                return null;
            }
            catch (SyncTransportException ex) when (ex.Kind == SyncFailureKind.Refused || ex.Kind == SyncFailureKind.Transient)
            {
                _binding = null;
                return ex.HttpStatus == 422 ? "CRM отклонила реквизиты чека." : unavailable;
            }
            catch (JsonException) { _binding = null; return unavailable; }
        }

        private void Mark(string uid, string state, string parts = null)
        {
            using var c = _db.Open();
            using var cmd = Sql.Cmd(c, @"UPDATE receipt_sync SET state=@s,checked_at=@t,assemblies=@a
                WHERE receipt_uid=@u AND state='acked'", "@u", uid, "@s", state, "@t", Db.Iso(DateTime.UtcNow), "@a", parts);
            cmd.ExecuteNonQuery();
        }
    }
}
