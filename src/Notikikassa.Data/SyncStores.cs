using System;
using System.Collections.Generic;
using System.Globalization;
using Notikikassa.Core.Sync;

namespace Notikikassa.Data
{
    /// <summary>Очередь sync_outbox для движка обмена (план 6.2).</summary>
    public class OutboxRepository : IOutboxStore
    {
        private readonly Db _db;
        public OutboxRepository(Db db) { _db = db; }

        public IList<OutboxEvent> TakeDue(DateTime nowUtc, int limit)
        {
            var list = new List<OutboxEvent>();
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, @"SELECT seq,event_uid,event_type,schema_version,entity_uid,user_uid,occurred_at,payload,payload_sha256,attempts,
                                         EXISTS(SELECT 1 FROM receipt_sync r WHERE r.event_uid=sync_outbox.event_uid AND r.extended=1)
                                         FROM sync_outbox WHERE status='pending'
                                         AND seq<=COALESCE((SELECT min(o.seq) FROM sync_outbox o JOIN receipt_sync r ON r.event_uid=o.event_uid
                                          WHERE o.status='pending' AND r.extended=1 AND o.next_attempt_at>@now),9223372036854775807)
                                         AND (next_attempt_at IS NULL OR next_attempt_at <= @now)
                                         ORDER BY seq LIMIT @lim", "@now", Db.Iso(nowUtc), "@lim", limit))
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                    list.Add(new OutboxEvent
                    {
                        Seq = r.GetInt64(0), EventUid = r.GetString(1), EventType = r.GetString(2), SchemaVersion = r.GetInt32(3),
                        EntityUid = r.GetString(4), UserUid = Db.Str(r.GetValue(5)), OccurredAt = Db.ParseIso(r.GetValue(6)),
                        Payload = r.GetString(7), PayloadSha256 = r.GetString(8), Attempts = r.GetInt32(9), ExtendedReceipt = r.GetInt32(10) == 1
                    });
            return list;
        }

        public void MarkAcked(string eventUid, DateTime atUtc) =>
            Exec("UPDATE sync_outbox SET status='acked', acked_at=@t, last_error=NULL, next_attempt_at=NULL WHERE event_uid=@u AND status='pending'", "@t", Db.Iso(atUtc), "@u", eventUid);

        public void MarkRejected(string eventUid, string error) =>
            Exec("UPDATE sync_outbox SET status='rejected', last_error=@e, next_attempt_at=NULL WHERE event_uid=@u AND status='pending'", "@e", Trim(error), "@u", eventUid);

        public void MarkRetry(string eventUid, int attempts, DateTime nextAttemptUtc, string error) =>
            Exec("UPDATE sync_outbox SET attempts=@a, next_attempt_at=@n, last_error=@e WHERE event_uid=@u AND status='pending'",
                "@a", attempts, "@n", Db.Iso(nextAttemptUtc), "@e", Trim(error), "@u", eventUid);

        public long LocalMaxSeq()
        {
            using (var c = _db.Open())
            {
                var v = Sql.Text(c, "SELECT value FROM app_meta WHERE key='outbox_last_seq'");
                return long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
            }
        }

        public int PendingCount()
        {
            using (var c = _db.Open()) return (int)Sql.Scalar(c, "SELECT COUNT(*) FROM sync_outbox WHERE status='pending'");
        }

        public IList<RejectedEvent> Rejected(int limit)
        {
            var list = new List<RejectedEvent>();
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, "SELECT seq,event_type,last_error FROM sync_outbox WHERE status='rejected' ORDER BY seq DESC LIMIT @l", "@l", limit))
            using (var r = cmd.ExecuteReader())
                while (r.Read()) list.Add(new RejectedEvent { Seq = r.GetInt64(0), EventType = r.GetString(1), Error = Db.Str(r.GetValue(2)) });
            return list;
        }

        /// <summary>Решение Р10: подтверждённые — 90 дней; ожидающие и отклонённые не удаляются никогда.</summary>
        public int PruneAcked(DateTime olderThanUtc)
        {
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, "DELETE FROM sync_outbox WHERE status='acked' AND acked_at < @t", "@t", Db.Iso(olderThanUtc)))
                return cmd.ExecuteNonQuery();
        }

        private void Exec(string sql, params object[] kv)
        {
            using (var c = _db.Open()) using (var cmd = Sql.Cmd(c, sql, kv)) cmd.ExecuteNonQuery();
        }

        private static string Trim(string s) => s == null ? null : (s.Length > 1000 ? s.Substring(0, 1000) : s);
    }

    /// <summary>Состояние подключения к CRM в app_meta (сохраняется в базе и в её резервных копиях; токен — нет).</summary>
    public class SyncStateStore : ISyncStateStore
    {
        private readonly AppMetaRepository _meta;
        public SyncStateStore(AppMetaRepository meta) { _meta = meta; }

        public string BaseUrl { get => Nz(_meta.Get("crm_base_url")); set => _meta.Set("crm_base_url", value ?? ""); }
        public string DevicePublicId { get => Nz(_meta.Get("crm_device_public_id")); set => _meta.Set("crm_device_public_id", value ?? ""); }
        public bool TerminalBlocked { get => _meta.Get("terminal_blocked") == "1"; set => _meta.Set("terminal_blocked", value ? "1" : "0"); }
        public bool ReconcileRequired { get => _meta.Get("reconcile_required") == "1"; set => _meta.Set("reconcile_required", value ? "1" : "0"); }
        public DateTime? LastSyncOkUtc { get => Time("crm_last_sync_ok_at"); set => _meta.Set("crm_last_sync_ok_at", value.HasValue ? Db.Iso(value.Value) : ""); }
        public string LastSyncError { get => Nz(_meta.Get("crm_last_sync_error")); set => _meta.Set("crm_last_sync_error", value ?? ""); }
        public long ServerTimeOffsetMs
        {
            get => long.TryParse(_meta.Get("crm_server_time_offset_ms"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? v : 0;
            set => _meta.Set("crm_server_time_offset_ms", value.ToString(CultureInfo.InvariantCulture));
        }
        public DateTime? LastPruneUtc { get => Time("outbox_last_prune_at"); set => _meta.Set("outbox_last_prune_at", value.HasValue ? Db.Iso(value.Value) : ""); }
        public bool StaffImportSent { get => _meta.Get("crm_staff_import_sent") == "1"; set => _meta.Set("crm_staff_import_sent", value ? "1" : "0"); }
        public string PendingCatalogJson { get => _meta.Get("crm_pending_catalog"); set => _meta.Set("crm_pending_catalog", value ?? ""); }
        public bool ImportSent { get => _meta.Get("crm_import_sent") == "1"; set => _meta.Set("crm_import_sent", value ? "1" : "0"); }
        public bool CatalogManaged => _meta.Get("catalog_managed") == "1";
        public long ReconciledMaxSeq
        {
            get => long.TryParse(_meta.Get("reconciled_max_seq"), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0;
            set => _meta.Set("reconciled_max_seq", value.ToString(CultureInfo.InvariantCulture));
        }
        public string ReconcileProblem { get => Nz(_meta.Get("reconcile_problem")); set => _meta.Set("reconcile_problem", value ?? ""); }
        public string DatabaseId => _meta.DatabaseId;
        public string TerminalCode => _meta.TerminalCode;

        private DateTime? Time(string key)
        {
            var v = _meta.Get(key);
            return string.IsNullOrEmpty(v) ? (DateTime?)null : Db.ParseIso(v);
        }

        private static string Nz(string v) => string.IsNullOrEmpty(v) ? null : v;
    }
}
