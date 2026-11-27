using System;
using Notikikassa.Core.Sync;

namespace Notikikassa.Data
{
    /// <summary>Таблица remote_commands: итог каждой команды CRM, чтобы повторно полученная не выполнялась второй раз (план 7.1).</summary>
    public class RemoteCommandStore : IRemoteCommandStore
    {
        private readonly Db _db;
        public RemoteCommandStore(Db db) { _db = db; }

        public RemoteCommandRecord Get(string uid)
        {
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, "SELECT command_uid,type,status,result_code,result,event_uid,reported FROM remote_commands WHERE command_uid=@u", "@u", uid ?? ""))
            using (var r = cmd.ExecuteReader())
                return r.Read()
                    ? new RemoteCommandRecord
                    {
                        Uid = r.GetString(0), Type = r.GetString(1), Status = r.GetString(2), ResultCode = Db.Str(r.GetValue(3)),
                        ResultJson = Db.Str(r.GetValue(4)), EventUid = Db.Str(r.GetValue(5)), Reported = r.GetInt64(6) == 1
                    }
                    : null;
        }

        public void Save(RemoteCommandRecord x)
        {
            var now = Db.Iso(DateTime.UtcNow);
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, @"INSERT INTO remote_commands(command_uid,type,status,received_at,finished_at,result_code,result,event_uid,reported)
                                         VALUES(@u,@t,@s,@now,@f,@rc,@r,@e,@rep)
                                         ON CONFLICT(command_uid) DO UPDATE SET status=excluded.status, finished_at=COALESCE(remote_commands.finished_at, excluded.finished_at),
                                           result_code=excluded.result_code, result=excluded.result, event_uid=excluded.event_uid, reported=excluded.reported",
                "@u", x.Uid, "@t", x.Type ?? "", "@s", x.Status, "@now", now, "@f", x.IsFinal ? now : null, "@rc", x.ResultCode, "@r", x.ResultJson,
                "@e", x.EventUid, "@rep", x.Reported ? 1 : 0))
                cmd.ExecuteNonQuery();
        }

        public string EventUid(string eventType, string entityUid)
        {
            using (var c = _db.Open())
            {
                var v = Sql.Text(c, "SELECT event_uid FROM sync_outbox WHERE event_type=@t AND entity_uid=@e", "@t", eventType ?? "", "@e", entityUid ?? "");
                return v.Length == 0 ? null : v;
            }
        }

        public bool AnyWaiting()
        {
            using (var c = _db.Open()) return Sql.Scalar(c, "SELECT COUNT(*) FROM remote_commands WHERE status='waiting'") > 0;
        }
    }
}
