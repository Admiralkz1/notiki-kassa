using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Notikikassa.Core.Sync;

namespace Notikikassa.Sync
{
    /// <summary>
    /// HTTPS-обмен с CRM (docs/pos-api/README.md в репозитории CRM). Только https; сертификат проверяется штатно;
    /// TLS 1.2 включается явно (на Windows 8.1 .NET 4.8 сам его не предлагает). Ответы CRM переводятся в
    /// SyncTransportException: подтверждённый отзыв — Revoked, всё сетевое и 5xx — Transient.
    /// </summary>
    public class HttpSyncTransport : ISyncTransport, IDisposable
    {
        private readonly HttpClient _http;

        static HttpSyncTransport()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        }

        public HttpSyncTransport(HttpMessageHandler handler = null, TimeSpan? timeout = null)
        {
            _http = handler == null ? new HttpClient() : new HttpClient(handler);
            _http.Timeout = timeout ?? TimeSpan.FromSeconds(30);
        }

        public EnrollResult Enroll(string baseUrl, string code, string databaseId, string terminalCode, string appVersion, int schema)
        {
            var json = Post(baseUrl, "/api/pos/v1/enroll", null, new JObject
            {
                ["code"] = code, ["database_id"] = databaseId, ["terminal_code"] = terminalCode, ["app_version"] = appVersion, ["schema"] = schema
            });
            return new EnrollResult
            {
                DevicePublicId = (string)json["device_public_id"], Token = (string)json["token"],
                ServerTimeUtc = Time(json["server_time"]), MaxSeq = (long?)json["max_seq"] ?? 0
            };
        }

        public HeartbeatResult Heartbeat(SyncCredentials c, HeartbeatRequest r)
        {
            var json = Post(c.BaseUrl, "/api/pos/v1/heartbeat", c.Token, new JObject
            {
                ["database_id"] = c.DatabaseId, ["app_version"] = c.AppVersion, ["schema"] = c.Schema,
                ["local_max_seq"] = r.LocalMaxSeq, ["pending"] = r.Pending, ["last_error"] = Cut(r.LastError, 2000)
            });
            var result = new HeartbeatResult
            {
                ServerTimeUtc = Time(json["server_time"]), MaxSeq = (long?)json["max_seq"] ?? 0,
                ContiguousSeq = (long?)json["contiguous_seq"] ?? 0, ReconcileRequired = (bool?)json["reconcile_required"] ?? false
            };
            if (json["open_gaps"] is JArray gaps)
                foreach (var g in gaps) result.OpenGaps.Add(new[] { (long)g[0], (long)g[1] });
            return result;
        }

        public EventsResult SendEvents(SyncCredentials c, IList<OutboxEvent> events)
        {
            var arr = new JArray();
            foreach (var e in events)
                arr.Add(new JObject
                {
                    ["event_uid"] = e.EventUid, ["seq"] = e.Seq, ["type"] = e.EventType, ["schema_version"] = e.SchemaVersion,
                    ["entity_uid"] = e.EntityUid, ["user_uid"] = e.UserUid,
                    ["occurred_at"] = e.OccurredAt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                    // Ровно та строка, что лежит в очереди: CRM проверяет SHA-256 по ней.
                    ["payload"] = e.Payload, ["payload_sha256"] = e.PayloadSha256
                });
            var json = Post(c.BaseUrl, "/api/pos/v1/events", c.Token, new JObject
            {
                ["database_id"] = c.DatabaseId, ["terminal_code"] = c.TerminalCode, ["app_version"] = c.AppVersion, ["schema"] = c.Schema, ["events"] = arr
            });
            var result = new EventsResult { ServerTimeUtc = Time(json["server_time"]), MaxSeq = (long?)json["max_seq"] ?? 0, ContiguousSeq = (long?)json["contiguous_seq"] ?? 0 };
            if (json["results"] is JArray results)
                foreach (var r in results)
                    result.Results.Add(new EventResult { EventUid = (string)r["event_uid"], Status = Status((string)r["status"]), Code = (string)r["code"], Message = (string)r["message"] });
            return result;
        }

        public static EventResultStatus Status(string s)
        {
            switch (s)
            {
                case "accepted": return EventResultStatus.Accepted;
                case "duplicate": return EventResultStatus.Duplicate;
                case "pending_dependency": return EventResultStatus.PendingDependency;
                case "rejected": return EventResultStatus.Rejected;
                case "conflict": return EventResultStatus.Conflict;
                case "seq_conflict": return EventResultStatus.SeqConflict;
                default: return EventResultStatus.Unknown;
            }
        }

        private JObject Post(string baseUrl, string path, string token, JObject body)
        {
            if (!Uri.TryCreate(baseUrl + path, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                throw new SyncTransportException(SyncFailureKind.Refused, "Адрес CRM должен начинаться с https://.");
            using (var request = new HttpRequestMessage(HttpMethod.Post, uri))
            {
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
                HttpResponseMessage response;
                string text;
                try
                {
                    response = _http.SendAsync(request).GetAwaiter().GetResult();
                    text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is System.Threading.Tasks.TaskCanceledException || ex is WebException || ex is System.IO.IOException)
                {
                    throw new SyncTransportException(SyncFailureKind.Transient, "Нет связи с CRM: " + Root(ex).Message, null, null, ex);
                }
                using (response)
                {
                    JObject json = null;
                    try { json = string.IsNullOrWhiteSpace(text) ? new JObject() : JObject.Parse(text); } catch (JsonException) { }
                    var status = (int)response.StatusCode;
                    var code = (string)json?["code"];
                    var message = (string)json?["message"] ?? response.ReasonPhrase;
                    if (response.IsSuccessStatusCode && json != null) return json;
                    if (response.IsSuccessStatusCode) throw new SyncTransportException(SyncFailureKind.Transient, "CRM вернула непонятный ответ.", status);
                    if ((status == 401 && code == "device_revoked") || (status == 403 && code == "device_blocked"))
                        throw new SyncTransportException(SyncFailureKind.Revoked, message, status, code);
                    if (status == 401) throw new SyncTransportException(SyncFailureKind.Unauthenticated, message, status, code);
                    if (status == 409 && code == "database_mismatch") throw new SyncTransportException(SyncFailureKind.DatabaseMismatch, message, status, code);
                    if (status == 429 || status == 408 || status >= 500)
                        throw new SyncTransportException(SyncFailureKind.Transient, $"CRM временно недоступна ({status}).", status, code);
                    throw new SyncTransportException(SyncFailureKind.Refused, message ?? $"Ошибка {status}", status, code);
                }
            }
        }

        private static Exception Root(Exception e) { while (e.InnerException != null) e = e.InnerException; return e; }

        private static DateTime Time(JToken t)
        {
            if (t == null || t.Type == JTokenType.Null) return DateTime.UtcNow;
            if (t.Type == JTokenType.Date) return ((DateTime)t).ToUniversalTime();
            return DateTime.Parse((string)t, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        }

        private static string Cut(string s, int n) => s == null || s.Length <= n ? s : s.Substring(0, n);

        public void Dispose() => _http.Dispose();
    }
}
