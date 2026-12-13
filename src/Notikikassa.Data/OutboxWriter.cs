using System;
using System.Data.SQLite;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Notikikassa.Data
{
    /// <summary>
    /// Типы событий для синхронизации с CRM (формат v2, docs/SYNC_EVENTS.md; события, записанные до обновления, остаются версии 1).
    /// Каждое событие создаёт ровно одну новую запись со своим uid (entity_uid).
    /// </summary>
    public static class SyncEventTypes
    {
        public const int SchemaVersion = 3;
        public const string ShiftOpened = "shift.opened";
        public const string ShiftClosed = "shift.closed";
        public const string CashMovementRecorded = "cash_movement.recorded";
        public const string SaleCompleted = "sale.completed";
        public const string RefundCreated = "refund.created";
        public const string PhysicalReturnReceived = "refund.physical_received";
        public const string ShiftCloseRequested = "shift.close_requested";
        public const string ShiftCloseRequestCancelled = "shift.close_request_cancelled";
        public const string ShiftCountRecorded = "shift.count_recorded";
    }

    /// <summary>
    /// Запись события в очередь sync_outbox в ПЕРЕДАННОМ соединении — внутри транзакции операции.
    /// Номер seq берётся из счётчика app_meta.outbox_last_seq в той же транзакции.
    /// </summary>
    public static class OutboxWriter
    {
        internal static void Enqueue(SQLiteConnection c, string eventType, string entityUid, string userUid, DateTime occurredAtUtc, JObject payload)
        {
            if (string.IsNullOrEmpty(entityUid)) throw new InvalidOperationException("У записи нет uid: событие для синхронизации не может быть создано.");
            using (var cmd = Sql.Cmd(c, "UPDATE app_meta SET value = CAST(CAST(value AS INTEGER) + 1 AS TEXT) WHERE key = 'outbox_last_seq'"))
                if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Счётчик очереди синхронизации не найден (outbox_last_seq).");
            var seq = Convert.ToInt64(Sql.Text(c, "SELECT value FROM app_meta WHERE key = 'outbox_last_seq'"));

            var eventUid = Guid.NewGuid().ToString("D");
            var receiptUid = eventType == SyncEventTypes.SaleCompleted ? "ks-" + entityUid :
                eventType == SyncEventTypes.RefundCreated ? "kr-" + entityUid : null;
            if (receiptUid != null && ReceiptExchange.Active(c))
                payload["receipt"] = ReceiptExchange.Metadata(c, receiptUid);
            var json = payload.ToString(Formatting.None);
            using (var cmd = Sql.Cmd(c, @"INSERT INTO sync_outbox(seq,event_uid,event_type,schema_version,entity_uid,user_uid,occurred_at,payload,payload_sha256,status,created_at)
                                         VALUES(@seq,@eu,@t,@v,@ent,@u,@o,@p,@h,'pending',@c)",
                "@seq", seq, "@eu", eventUid, "@t", eventType, "@v", SyncEventTypes.SchemaVersion, "@ent", entityUid,
                "@u", userUid, "@o", Db.Iso(occurredAtUtc), "@p", json, "@h", Sha256Hex(json), "@c", Db.Iso(DateTime.UtcNow)))
                cmd.ExecuteNonQuery();
            if (receiptUid != null)
            {
                using var track = Sql.Cmd(c, @"INSERT INTO receipt_sync(receipt_uid,event_uid,entity_uid,payload_sha256,extended,state)
                    VALUES(@r,@e,@u,@h,@x,'pending') ON CONFLICT(receipt_uid) DO NOTHING", "@r", receiptUid, "@e", eventUid,
                    "@u", entityUid, "@h", Sha256Hex(json), "@x", payload["receipt"] == null ? 0 : 1);
                track.ExecuteNonQuery();
            }
        }

        /// <summary>uid записи по id в этом соединении; null — записи нет.</summary>
        internal static string Uid(SQLiteConnection c, string table, long? id)
        {
            if (id == null) return null;
            var v = Sql.Text(c, "SELECT uid FROM " + table + " WHERE id = @id", "@id", id.Value);
            return v.Length == 0 ? null : v;
        }

        public static string Sha256Hex(string text)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
                var sb = new StringBuilder(bytes.Length * 2);
                foreach (var b in bytes) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }
    }
}
