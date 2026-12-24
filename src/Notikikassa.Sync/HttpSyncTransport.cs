using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Sync;

namespace Notikikassa.Sync
{
    /// <summary>
    /// HTTPS-обмен с CRM (docs/pos-api/README.md в репозитории CRM). Только https; сертификат проверяется штатно;
    /// TLS 1.2 включается явно (на Windows 8.1 .NET 4.8 сам его не предлагает). Ответы CRM переводятся в
    /// SyncTransportException: подтверждённый отзыв — Revoked, всё сетевое и 5xx — Transient.
    /// </summary>
    public class HttpSyncTransport : IPrintTransport, IReceiptTransport, ISyncTransport, ICatalogPhotoTransport, ISerializedAssignmentTransport, IDisposable
    {
        private readonly HttpClient _http;

        static HttpSyncTransport()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        }

        public HttpSyncTransport(HttpMessageHandler handler = null, TimeSpan? timeout = null)
        {
            _http = handler == null ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) : new HttpClient(handler);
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
                ["supports_serialized_v3"] = true,
                ["local_max_seq"] = r.LocalMaxSeq, ["pending"] = r.Pending, ["last_error"] = Cut(r.LastError, 2000),
                ["reconciled_max_seq"] = r.ReconciledMaxSeq.HasValue ? (JToken)r.ReconciledMaxSeq.Value : JValue.CreateNull()
            });
            var result = new HeartbeatResult
            {
                ServerTimeUtc = Time(json["server_time"]), MaxSeq = (long?)json["max_seq"] ?? 0,
                ContiguousSeq = (long?)json["contiguous_seq"] ?? 0, ReconcileRequired = (bool?)json["reconcile_required"] ?? false
            };
            if (json["open_gaps"] is JArray gaps)
                foreach (var g in gaps) result.OpenGaps.Add(new[] { (long)g[0], (long)g[1] });
            if (json["confirmed_lost"] is JArray lost)
                foreach (var g in lost) result.ConfirmedLost.Add(new[] { (long)g[0], (long)g[1] });
            return result;
        }

        public string SendPrintHistory(SyncCredentials c, string events)
        {
            if (!Supports(c, "print_history")) return null;
            using var reader = new JsonTextReader(new System.IO.StringReader(events)) { DateParseHandling = DateParseHandling.None };
            return Post(c.BaseUrl, "/api/pos/v1/receipts/print-events", c.Token, new JObject
            {
                ["version"] = 1, ["database_id"] = c.DatabaseId, ["terminal_code"] = c.TerminalCode,
                ["events"] = JArray.Load(reader)
            }).ToString(Formatting.None);
        }

        public bool SupportsReceipts(SyncCredentials c) => Supports(c, "receipts");

        private bool Supports(SyncCredentials c, string capability)
        {
            var json = Send(HttpMethod.Get, c.BaseUrl, "/api/pos/v1/receipts/capabilities?database_id=" +
                Uri.EscapeDataString(c.DatabaseId) + "&terminal_code=" + Uri.EscapeDataString(c.TerminalCode), c.Token, null);
            return json["database_id"]?.Type == JTokenType.String && (string)json["database_id"] == c.DatabaseId
                && json["terminal_code"]?.Type == JTokenType.String && (string)json["terminal_code"] == c.TerminalCode
                && json[capability] is JArray versions && versions.Any(v => v.Type == JTokenType.Integer && v.ToString() == "1");
        }

        public string ReceiptStatus(SyncCredentials c, string[] uids) =>
            Post(c.BaseUrl, "/api/pos/v1/receipts/status", c.Token, new JObject
            {
                ["database_id"] = c.DatabaseId, ["terminal_code"] = c.TerminalCode, ["receipt_uids"] = new JArray(uids)
            }).ToString(Formatting.None);

        public bool AttachReceipt(SyncCredentials c, string eventUid, string entityUid, string hash, string receipt)
        {
            var meta = ParseRaw(receipt);
            var reply = Post(c.BaseUrl, "/api/pos/v1/receipts/attach", c.Token, new JObject
            {
                ["database_id"] = c.DatabaseId, ["terminal_code"] = c.TerminalCode, ["event_uid"] = eventUid,
                ["entity_uid"] = entityUid, ["payload_sha256"] = hash, ["receipt"] = meta
            });
            return (string)reply["state"] == "attached" && JToken.DeepEquals(reply["receipt_uid"], meta["receipt_uid"]);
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
            var extended = events.Any(e => e.ExtendedReceipt || ParseRaw(e.Payload).Property("receipt") != null);
            if (extended && (!events.All(e => ParseRaw(e.Payload).Property("receipt") != null) || !SupportsReceipts(c)))
                throw new SyncTransportException(SyncFailureKind.Transient, "Чек сохранён локально, CRM не подтвердила поддержку.");
            var json = Post(c.BaseUrl, extended ? "/api/pos/v1/receipts/events" : "/api/pos/v1/events", c.Token, new JObject
            {
                ["database_id"] = c.DatabaseId, ["terminal_code"] = c.TerminalCode, ["app_version"] = c.AppVersion, ["schema"] = c.Schema, ["events"] = arr
            });
            var result = new EventsResult { ServerTimeUtc = Time(json["server_time"]), MaxSeq = (long?)json["max_seq"] ?? 0, ContiguousSeq = (long?)json["contiguous_seq"] ?? 0 };
            if (json["results"] is JArray results)
                foreach (var r in results)
                    result.Results.Add(new EventResult { EventUid = (string)r["event_uid"], Status = Status((string)r["status"]), Code = (string)r["code"], Message = (string)r["message"] });
            return result;
        }

        public void SendCatalogImport(SyncCredentials c, string bodyJson) => Send(HttpMethod.Post, c.BaseUrl, "/api/pos/v1/catalog/import", c.Token, bodyJson);

        public void SendStaffImport(SyncCredentials c, string bodyJson) => Send(HttpMethod.Post, c.BaseUrl, "/api/pos/v1/staff/import", c.Token, bodyJson);

        public ChangesPage GetChanges(SyncCredentials c, long cursor, int limit)
        {
            var json = Send(HttpMethod.Get, c.BaseUrl, "/api/pos/v1/changes?cursor=" + cursor.ToString(CultureInfo.InvariantCulture)
                + "&limit=" + limit.ToString(CultureInfo.InvariantCulture), c.Token, null);
            var page = new ChangesPage { CatalogPhotoSync = (bool?)json["catalog_photo_sync"] ?? false, NextCursor = (long?)json["next_cursor"] ?? cursor, HasMore = (bool?)json["has_more"] ?? false };
            if (json["items"] is JArray items)
                foreach (var t in items)
                {
                    if (!(t is JObject i)) continue;
                    page.Items.Add(new ChangeItem
                    {
                        Type = (string)i["type"], Uid = (string)i["uid"], Name = (string)i["name"], SortOrder = (int?)i["sort_order"] ?? 0,
                        HasMainPhoto = i.Property("main_photo_hash") != null, MainPhotoHash = (string)i["main_photo_hash"],
                        IsActive = (bool?)i["is_active"] ?? false, CategoryUid = (string)i["category_uid"], ItemType = (string)i["item_type"],
                        SearchTerms = (string)i["search_terms"],
                        Description = (string)i["description"], Sku = (string)i["sku"], Barcode = (string)i["barcode"],
                        SalePrice = Integer(i["sale_price"]) ?? 0, PurchasePrice = Integer(i["purchase_price"]), TrackingMode = (string)i["tracking_mode"] ?? "quantity",
                        Role = (string)i["role"], Allowed = (bool?)i["allowed"] ?? false, LocalUid = (string)i["local_uid"], ItemUid = (string)i["item_uid"],
                        Unit = (string)i["unit"], InventoryManaged = (bool?)i["inventory_managed"] ?? false, StockKnown = (bool?)i["stock_known"] ?? false,
                        OnHand = (int?)i["on_hand"] ?? 0, LowStockThreshold = (int?)i["low_stock_threshold"], ThroughEventSeq = (long?)i["through_event_seq"] ?? 0
                    });
                }
            return page;
        }

        public string UploadPhoto(SyncCredentials c, string uid, string sha256, byte[] contents)
        {
            var json = Post(c.BaseUrl, "/api/pos/v1/catalog/photos/" + Uri.EscapeDataString(uid), c.Token, new JObject
            {
                ["database_id"] = c.DatabaseId, ["sha256"] = sha256, ["content"] = Convert.ToBase64String(contents)
            });
            return (string)json["status"];
        }

        public byte[] DownloadPhoto(SyncCredentials c, string uid, string sha256)
        {
            var json = Send(HttpMethod.Get, c.BaseUrl, "/api/pos/v1/catalog/photos/" + Uri.EscapeDataString(uid)
                + "/" + Uri.EscapeDataString(sha256), c.Token, null);
            var content = (string)json["content"];
            if ((string)json["sha256"] != sha256 || content == null || content.Length > 13981016)
                throw new SyncTransportException(SyncFailureKind.Refused, "CRM вернула некорректное фото.");
            try { return Convert.FromBase64String(content); }
            catch (FormatException ex)
            {
                throw new SyncTransportException(SyncFailureKind.Refused, "CRM вернула некорректное фото.", inner: ex);
            }
        }

        public IList<SerializedAssignment> GetSerializedAssignments(SyncCredentials c)
        {
            var json = Send(HttpMethod.Get, c.BaseUrl, "/api/pos/v1/serialized-assignments", c.Token, null);
            var assignments = json["assignments"] as JArray;
            if (assignments == null)
                throw new SyncTransportException(SyncFailureKind.Transient, "CRM вернула некорректный список серийных назначений; локальные назначения не изменены.");
            var result = new List<SerializedAssignment>();
            foreach (var token in assignments)
            {
                    if (!(token is JObject a))
                        throw new SyncTransportException(SyncFailureKind.Transient, "CRM вернула некорректную запись серийного назначения; локальные назначения не изменены.");
                    result.Add(new SerializedAssignment
                    {
                        AssignmentUid = (string)a["assignment_uid"],
                        Generation = (int?)a["generation"] ?? 0,
                        Capability = (string)a["capability"],
                        InstanceUid = (string)a["instance_uid"],
                        InventoryCode = (string)a["inventory_code"],
                        SerialNumber = (string)a["serial_number"],
                        CatalogItemUid = (string)a["catalog_item_uid"],
                        Name = (string)a["name"],
                        Sku = (string)a["sku"],
                        SalePrice = Integer(a["sale_price"]) ?? 0
                    });
            }
            return result;
        }

        public CommandsPage GetCommands(SyncCredentials c)
        {
            var json = Send(HttpMethod.Get, c.BaseUrl, "/api/pos/v1/commands", c.Token, null);
            var page = new CommandsPage { ServerTimeUtc = Time(json["server_time"]) };
            if (json["commands"] is JArray list)
                foreach (var t in list)
                {
                    if (!(t is JObject x)) continue;
                    var p = x["params"] as JObject;
                    page.Commands.Add(new RemoteCommand
                    {
                        Uid = (string)x["uid"], Type = (string)x["type"], TargetStaffUid = (string)x["target_staff_uid"], TargetShiftUid = (string)x["target_shift_uid"],
                        OpeningAmount = Integer(p?["opening_amount"]), Mode = (string)p?["mode"], ActualAmount = Integer(p?["actual_amount"]), Reason = (string)x["reason"],
                        IssuedAtUtc = Time(x["issued_at"]), ExpiresAtUtc = Time(x["expires_at"]),
                        InitiatorPublicId = (string)x["initiator"]?["crm_user_public_id"], InitiatorName = (string)x["initiator"]?["name"]
                    });
                }
            return page;
        }

        public void ReportCommand(SyncCredentials c, string uid, string status, string resultCode, string resultJson, string eventUid)
        {
            JToken result = JValue.CreateNull();
            if (!string.IsNullOrEmpty(resultJson)) result = JObject.Parse(resultJson);
            Post(c.BaseUrl, "/api/pos/v1/commands/" + Uri.EscapeDataString(uid) + "/status", c.Token, new JObject
            {
                ["database_id"] = c.DatabaseId, ["status"] = status, ["result_code"] = resultCode, ["result"] = result, ["event_uid"] = eventUid
            });
        }

        public ReconcilePage GetReconcileEvents(SyncCredentials c, long afterSeq, int limit)
        {
            var json = Send(HttpMethod.Get, c.BaseUrl, "/api/pos/v1/reconcile/events?after_seq=" + afterSeq.ToString(CultureInfo.InvariantCulture)
                + "&limit=" + limit.ToString(CultureInfo.InvariantCulture), c.Token, null);
            var page = new ReconcilePage
            {
                MaxSeq = (long?)json["max_seq"] ?? 0, HasMore = (bool?)json["has_more"] ?? false, NextAfterSeq = (long?)json["next_after_seq"] ?? afterSeq
            };
            if (json["events"] is JArray events)
                foreach (var t in events)
                {
                    if (!(t is JObject e)) continue;
                    page.Events.Add(new ReconcileEvent
                    {
                        EventUid = (string)e["event_uid"], Seq = (long)e["seq"], Type = (string)e["type"], SchemaVersion = (int?)e["schema_version"] ?? 1,
                        EntityUid = (string)e["entity_uid"], UserUid = (string)e["user_uid"], OccurredAt = Time(e["occurred_at"]),
                        PayloadJson = e["payload"] is JObject po ? po.ToString(Formatting.None) : (string)e["payload"],
                        PayloadSha256 = (string)e["payload_sha256"], Status = (string)e["status"]
                    });
                }
            if (json["missing"] is JArray missing) foreach (var g in missing) page.Missing.Add(new[] { (long)g[0], (long)g[1] });
            if (json["confirmed_lost"] is JArray lost) foreach (var g in lost) page.ConfirmedLost.Add(new[] { (long)g[0], (long)g[1] });
            return page;
        }

        /// <summary>Сумма — только целое число (тиыны): дробное или строка — ошибка формата, а не округление.</summary>
        private static long? Integer(JToken t)
        {
            if (t == null || t.Type == JTokenType.Null) return null;
            if (t.Type != JTokenType.Integer) throw new SyncTransportException(SyncFailureKind.Refused, "CRM прислала сумму не целым числом.");
            return (long)t;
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

        private JObject Post(string baseUrl, string path, string token, JObject body) => Send(HttpMethod.Post, baseUrl, path, token, body.ToString(Formatting.None));

        private JObject Send(HttpMethod method, string baseUrl, string path, string token, string body)
        {
            if (!Uri.TryCreate(baseUrl + path, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                throw new SyncTransportException(SyncFailureKind.Refused, "Адрес CRM должен начинаться с https://.");
            using (var request = new HttpRequestMessage(method, uri))
            {
                if (path.StartsWith("/api/pos/v1/receipts/", StringComparison.Ordinal))
                    request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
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
                    // Даты не переводятся в DateTime: строки времени в содержимом событий (сверка) остаются ровно такими, как в CRM.
                    try { json = string.IsNullOrWhiteSpace(text) ? new JObject() : ParseRaw(text); } catch (JsonException) { }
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

        private static JObject ParseRaw(string text)
        {
            using (var reader = new JsonTextReader(new System.IO.StringReader(text)) { DateParseHandling = DateParseHandling.None })
                return JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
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
