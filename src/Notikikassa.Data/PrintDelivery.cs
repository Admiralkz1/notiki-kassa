using System;
using System.Data.SQLite;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Notikikassa.Core.Sync;

namespace Notikikassa.Data
{
    public sealed class PrintDelivery
    {
        private readonly Db _db;
        private readonly IPrintTransport _transport;

        public PrintDelivery(Db db, IPrintTransport transport) { _db = db; _transport = transport; }

        private JArray Read()
        {
            var events = new JArray();
            using var c = _db.Open();
            using var cmd = Sql.Cmd(c, @"SELECT o.event_uid,o.request_uid,o.phase,r.receipt_uid,r.actor_uid,r.installation_uid,
                r.requested_at,r.channel,r.width_mm,r.kind,f.outcome,f.finished_at,f.error_code
                FROM receipt_print_outbox o JOIN receipt_print_requests r ON r.request_uid=o.request_uid
                LEFT JOIN receipt_print_results f ON f.request_uid=r.request_uid
                WHERE (o.retry_at IS NULL OR o.retry_at<=@now)
                AND (o.phase='requested' OR NOT EXISTS (SELECT 1 FROM receipt_print_outbox q
                    WHERE q.request_uid=o.request_uid AND q.phase='requested'))
                ORDER BY o.rowid LIMIT 50", "@now", Db.Iso(DateTime.UtcNow));
            using var row = cmd.ExecuteReader();
            while (row.Read())
            {
                var e = new JObject { ["event_uid"] = row.GetString(0), ["request_uid"] = row.GetString(1), ["phase"] = row.GetString(2) };
                if (row.GetString(2) == "requested")
                {
                    e["receipt_uid"] = row.GetString(3);
                    e["actor_uid"] = row.GetString(4);
                    e["installation_uid"] = row.GetString(5);
                    e["at"] = row.GetString(6);
                    e["channel"] = row.GetString(7);
                    e["width_mm"] = row.GetInt32(8);
                    e["kind"] = row.GetString(9);
                    e["intent"] = row.GetString(9);
                }
                else
                {
                    e["outcome"] = row.GetString(10);
                    e["at"] = row.GetString(11);
                    if (!row.IsDBNull(12)) e["error_code"] = row.GetString(12);
                }
                events.Add(e);
            }
            return events;
        }

        public string Sync(SyncCredentials credentials)
        {
            var events = Read();
            if (events.Count == 0) return null;
            const string warning = "История печати ожидает передачи в CRM.";
            var results = new JArray();
            try
            {
                var response = _transport.SendPrintHistory(credentials, events.ToString(Formatting.None));
                if (response != null) results = JObject.Parse(response)["results"] as JArray ?? results;
            }
            catch (SyncTransportException ex) when (ex.Kind == SyncFailureKind.Refused || ex.Kind == SyncFailureKind.Transient) { }
            catch (JsonException) { }
            var pending = false;
            using var c = _db.Open();
            using var tx = c.BeginTransaction();
            foreach (var e in events)
            {
                var id = (string)e["event_uid"];
                var matches = results.OfType<JObject>().Where(x => JToken.DeepEquals(x["event_uid"], e["event_uid"])).ToList();
                var status = matches.Count == 1 ? matches[0]["status"]?.ToString() : null;
                if (status == "accepted" || status == "duplicate")
                {
                    using var ack = Sql.Cmd(c, "DELETE FROM receipt_print_outbox WHERE event_uid=@u", "@u", id);
                    ack.ExecuteNonQuery();
                    continue;
                }
                pending = true;
                var attempts = Sql.Scalar(c, "SELECT attempts FROM receipt_print_outbox WHERE event_uid=@u", "@u", id);
                var next = DateTime.UtcNow.AddSeconds(Math.Min(600, 5 * Math.Pow(2, Math.Min(7, attempts))));
                using var retry = Sql.Cmd(c, @"UPDATE receipt_print_outbox SET attempts=attempts+1,retry_at=@t,last_status=@s WHERE event_uid=@u",
                    "@t", Db.Iso(next), "@s", status == "conflict" || status == "rejected" ? status : "pending", "@u", id);
                retry.ExecuteNonQuery();
            }
            tx.Commit();
            return pending ? warning : null;
        }
    }
}
