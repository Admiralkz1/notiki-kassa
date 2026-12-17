using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Notikikassa.Core.Sync;
using Notikikassa.Sync;
using Xunit;

namespace Notikikassa.Data.Tests
{
    /// <summary>HTTP-клиент кассы против ответов CRM (docs/pos-api/README.md): разбор ответов и классификация ошибок.</summary>
    public class HttpSyncTransportTests
    {
        private class Handler : HttpMessageHandler
        {
            public Func<HttpRequestMessage, string, HttpResponseMessage> Respond;
            public HttpRequestMessage Last; public string LastBody;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                Last = request; LastBody = request.Content?.ReadAsStringAsync().Result;
                return Task.FromResult(Respond(request, LastBody));
            }
        }

        private static JObject Raw(string json)
        {
            using (var reader = new Newtonsoft.Json.JsonTextReader(new System.IO.StringReader(json)) { DateParseHandling = Newtonsoft.Json.DateParseHandling.None })
                return JObject.Load(reader);
        }

        private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
            new HttpResponseMessage(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        private static readonly SyncCredentials Cred = new SyncCredentials
        { BaseUrl = "https://crm-dev.notiki.kz", Token = "tok", DatabaseId = new string('a', 32), TerminalCode = "A1", AppVersion = "1.1.0", Schema = 12 };

        [Theory]
        [InlineData("1", true)]
        [InlineData("'1'", false)]
        [InlineData("2", false)]
        public void Receipt_batches_require_a_fresh_handshake_and_never_fall_back(string version, bool supported)
        {
            var paths = new List<string>();
            var h = new Handler { Respond = (request, body) =>
            {
                paths.Add(request.RequestUri.AbsolutePath);
                if (request.Method == HttpMethod.Get)
                    return Json(HttpStatusCode.OK, "{'database_id':'" + Cred.DatabaseId + "','terminal_code':'A1','receipts':[" + version + "]}");
                return Json(HttpStatusCode.NotFound, "{}");
            }};
            using var transport = new HttpSyncTransport(h);
            var events = new[] { new OutboxEvent { ExtendedReceipt = true, Payload = "{'receipt':{}}", OccurredAt = DateTime.UtcNow } };
            for (var i = 0; i < 2; i++) Assert.Throws<SyncTransportException>(() => transport.SendEvents(Cred, events));
            Assert.Equal(supported ? 4 : 2, paths.Count);
            Assert.Equal(2, paths.FindAll(x => x.EndsWith("/receipts/capabilities")).Count);
            Assert.DoesNotContain("/api/pos/v1/events", paths);
            if (supported) Assert.Equal("/api/pos/v1/receipts/events", paths[1]);
        }

        [Fact]
        public void Events_are_sent_with_bearer_token_and_payload_as_the_exact_string()
        {
            var h = new Handler { Respond = (r, b) => Json(HttpStatusCode.OK,
                "{\"server_time\":\"2026-11-26T09:00:00.000Z\",\"max_seq\":2,\"contiguous_seq\":2,\"open_gaps\":[],\"results\":[" +
                "{\"index\":0,\"event_uid\":\"e1\",\"status\":\"accepted\"},{\"index\":1,\"event_uid\":\"e2\",\"status\":\"rejected\",\"code\":\"invalid_total\",\"message\":\"Итог\"}]}") };
            var t = new HttpSyncTransport(h);
            var payload = "{\"a\":1,\"name\":\"Мышь\"}";
            var res = t.SendEvents(Cred, new List<OutboxEvent>
            {
                new OutboxEvent { EventUid = "e1", Seq = 1, EventType = "sale.completed", SchemaVersion = 1, EntityUid = new string('b', 32), Payload = payload, PayloadSha256 = "h", OccurredAt = new DateTime(2026, 11, 26, 8, 0, 0, DateTimeKind.Utc) },
                new OutboxEvent { EventUid = "e2", Seq = 2, EventType = "sale.completed", SchemaVersion = 1, EntityUid = new string('c', 32), Payload = "{}", PayloadSha256 = "h2", OccurredAt = DateTime.UtcNow }
            });

            Assert.Equal("https://crm-dev.notiki.kz/api/pos/v1/events", h.Last.RequestUri.ToString());
            Assert.Equal("Bearer", h.Last.Headers.Authorization.Scheme);
            Assert.Equal("tok", h.Last.Headers.Authorization.Parameter);
            var body = Raw(h.LastBody); // строки дат — как отправлены, без перевода в DateTime
            Assert.Equal(payload, (string)body["events"][0]["payload"]);          // строка, а не объект
            Assert.Equal("2026-11-26T08:00:00.000Z", (string)body["events"][0]["occurred_at"]);
            Assert.Equal("A1", (string)body["terminal_code"]);
            Assert.Equal(new string('a', 32), (string)body["database_id"]);
            Assert.Equal(EventResultStatus.Accepted, res.Results[0].Status);
            Assert.Equal(EventResultStatus.Rejected, res.Results[1].Status);
            Assert.Equal("invalid_total", res.Results[1].Code);
        }

        [Theory]
        [InlineData(401, "{\"code\":\"device_revoked\",\"message\":\"отозвана\"}", SyncFailureKind.Revoked)]
        [InlineData(403, "{\"code\":\"device_blocked\",\"message\":\"блок\"}", SyncFailureKind.Revoked)]
        [InlineData(401, "{\"code\":\"unauthenticated\",\"message\":\"нет\"}", SyncFailureKind.Unauthenticated)]
        [InlineData(409, "{\"code\":\"database_mismatch\",\"message\":\"база\"}", SyncFailureKind.DatabaseMismatch)]
        [InlineData(500, "<html>oops</html>", SyncFailureKind.Transient)]
        [InlineData(502, "", SyncFailureKind.Transient)]
        [InlineData(429, "", SyncFailureKind.Transient)]
        [InlineData(422, "{\"code\":\"enrollment_refused\",\"message\":\"Код неверен\"}", SyncFailureKind.Refused)]
        public void Http_errors_are_classified(int status, string body, SyncFailureKind kind)
        {
            var t = new HttpSyncTransport(new Handler { Respond = (r, b) => Json((HttpStatusCode)status, body) });
            var ex = Assert.Throws<SyncTransportException>(() => t.Heartbeat(Cred, new HeartbeatRequest()));
            Assert.Equal(kind, ex.Kind);
        }

        [Fact]
        public void Network_failure_is_transient_and_http_urls_are_refused()
        {
            var t = new HttpSyncTransport(new Handler { Respond = (r, b) => throw new HttpRequestException("DNS") });
            Assert.Equal(SyncFailureKind.Transient, Assert.Throws<SyncTransportException>(() => t.Heartbeat(Cred, new HeartbeatRequest())).Kind);
            var plain = new SyncCredentials { BaseUrl = "http://crm-dev.notiki.kz", Token = "tok", DatabaseId = Cred.DatabaseId };
            Assert.Equal(SyncFailureKind.Refused, Assert.Throws<SyncTransportException>(() => t.Heartbeat(plain, new HeartbeatRequest())).Kind);
        }

        [Fact]
        public void Enroll_and_heartbeat_answers_are_read()
        {
            var h = new Handler { Respond = (r, b) => r.RequestUri.AbsolutePath.EndsWith("/enroll")
                ? Json(HttpStatusCode.Created, "{\"device_public_id\":\"01J\",\"terminal_code\":\"A1\",\"token\":\"secret\",\"server_time\":\"2026-11-26T09:00:00.000Z\",\"max_seq\":4}")
                : Json(HttpStatusCode.OK, "{\"server_time\":\"2026-11-26T09:00:00.000Z\",\"max_seq\":5,\"contiguous_seq\":2,\"open_gaps\":[[3,4]],\"confirmed_lost\":[],\"reconcile_required\":true}") };
            var t = new HttpSyncTransport(h);
            var en = t.Enroll("https://crm-dev.notiki.kz", "CODE", Cred.DatabaseId, "A1", "1.1.0", 12);
            Assert.Null(h.Last.Headers.Authorization);
            Assert.Equal(new[] { "01J", "secret" }, new[] { en.DevicePublicId, en.Token });
            Assert.Equal(4, en.MaxSeq);
            Assert.Equal(new DateTime(2026, 11, 26, 9, 0, 0, DateTimeKind.Utc), en.ServerTimeUtc);

            var hb = t.Heartbeat(Cred, new HeartbeatRequest { LocalMaxSeq = 5, Pending = 1 });
            Assert.True(hb.ReconcileRequired);
            Assert.Equal(new long[] { 3, 4 }, hb.OpenGaps[0]);
            Assert.Equal(5, (long)JObject.Parse(h.LastBody)["local_max_seq"]);
            Assert.True((bool)JObject.Parse(h.LastBody)["supports_serialized_v3"]);
        }
    
        [Fact]
        public void Change_feed_is_read_with_get_and_amounts_must_be_integers()
        {
            var h = new Handler { Respond = (r, b) => Json(HttpStatusCode.OK,
                "{\"items\":[{\"type\":\"catalog_item\",\"uid\":\"" + new string('a', 32) + "\",\"category_uid\":\"" + new string('b', 32) + "\",\"item_type\":\"product\"," +
                "\"name\":\"Мышь\",\"description\":null,\"sku\":\"M185\",\"barcode\":null,\"sale_price\":500000,\"purchase_price\":null,\"is_active\":true}," +
                "{\"type\":\"staff\",\"uid\":\"" + new string('c', 32) + "\",\"name\":\"Айдар\",\"role\":\"cashier\",\"allowed\":false}]," +
                "\"next_cursor\":42,\"has_more\":true}") };
            var page = new HttpSyncTransport(h).GetChanges(Cred, 7, 500);
            Assert.Equal(HttpMethod.Get, h.Last.Method);
            Assert.Equal("https://crm-dev.notiki.kz/api/pos/v1/changes?cursor=7&limit=500", h.Last.RequestUri.ToString());
            Assert.Null(h.Last.Content);
            Assert.Equal(42, page.NextCursor);
            Assert.True(page.HasMore);
            Assert.Equal(500000, page.Items[0].SalePrice);
            Assert.Null(page.Items[0].PurchasePrice);
            Assert.False(page.Items[1].Allowed);

            h.Respond = (r, b) => Json(HttpStatusCode.OK, "{\"items\":[{\"type\":\"catalog_item\",\"sale_price\":5000.5}],\"next_cursor\":1,\"has_more\":false}");
            Assert.Throws<SyncTransportException>(() => new HttpSyncTransport(h).GetChanges(Cred, 0, 500));
        }

        [Fact]
        public void Imports_are_posted_as_the_prepared_json()
        {
            var h = new Handler { Respond = (r, b) => Json(HttpStatusCode.Accepted, "{\"import_public_id\":\"01J\",\"status\":\"draft\"}") };
            var t = new HttpSyncTransport(h);
            t.SendCatalogImport(Cred, "{\"database_id\":\"x\",\"categories\":[],\"items\":[]}");
            Assert.Equal("https://crm-dev.notiki.kz/api/pos/v1/catalog/import", h.Last.RequestUri.ToString());
            Assert.Equal("{\"database_id\":\"x\",\"categories\":[],\"items\":[]}", h.LastBody);
            t.SendStaffImport(Cred, "{\"staff\":[]}");
            Assert.Equal("https://crm-dev.notiki.kz/api/pos/v1/staff/import", h.Last.RequestUri.ToString());
        }


        [Fact]
        public void Invalid_serialized_assignment_feed_does_not_look_like_an_empty_revocation_list()
        {
            var h = new Handler { Respond = (r, b) => Json(HttpStatusCode.OK, "{\"server_time\":\"2026-12-10T09:00:00.000Z\"}") };
            var t = new HttpSyncTransport(h);

            var ex = Assert.Throws<SyncTransportException>(() => t.GetSerializedAssignments(Cred));

            Assert.Equal(SyncFailureKind.Transient, ex.Kind);
            Assert.Contains("назначений", ex.Message);
        }

        [Fact]
        public void Commands_are_read_and_statuses_reported_with_the_database_id()
        {
            var h = new Handler { Respond = (r, b) => Json(HttpStatusCode.OK,
                "{\"server_time\":\"2026-11-26T09:00:00.000Z\",\"commands\":[{\"uid\":\"c1\",\"type\":\"shift.close\",\"target_staff_uid\":null,\"target_shift_uid\":\"" + new string('a', 32) + "\"," +
                "\"params\":{\"mode\":\"forced_unverified\"},\"reason\":\"ушёл\",\"status\":\"pending\",\"issued_at\":\"2026-11-26T08:00:00.000Z\",\"expires_at\":\"2026-11-26T10:00:00.000Z\"," +
                "\"reauthenticated\":false,\"initiator\":{\"crm_user_public_id\":\"01J\",\"name\":\"Владелец\"}}]}") };
            var t = new HttpSyncTransport(h);
            var page = t.GetCommands(Cred);
            var c = page.Commands[0];
            Assert.Equal(new[] { "shift.close", "forced_unverified", "ушёл", "01J" }, new[] { c.Type, c.Mode, c.Reason, c.InitiatorPublicId });
            Assert.Equal(new DateTime(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc), c.ExpiresAtUtc);

            h.Respond = (r, b) => Json(HttpStatusCode.OK, "{\"uid\":\"c1\",\"status\":\"completed\"}");
            t.ReportCommand(Cred, "c1", "completed", "ok", "{\"shift_uid\":\"x\"}", "e1");
            Assert.Equal("https://crm-dev.notiki.kz/api/pos/v1/commands/c1/status", h.Last.RequestUri.ToString());
            var body = Raw(h.LastBody);
            Assert.Equal(Cred.DatabaseId, (string)body["database_id"]);
            Assert.Equal("x", (string)body["result"]["shift_uid"]);

            h.Respond = (r, b) => Json((HttpStatusCode)409, "{\"code\":\"command_expired\",\"message\":\"Срок\",\"status\":\"expired\"}");
            var ex = Assert.Throws<SyncTransportException>(() => t.ReportCommand(Cred, "c1", "executing", null, null, null));
            Assert.Equal("command_expired", ex.Code);
        }

        [Fact]
        public void Reconcile_events_keep_time_strings_exactly()
        {
            var h = new Handler { Respond = (r, b) => Json(HttpStatusCode.OK,
                "{\"events\":[{\"event_uid\":\"e1\",\"seq\":101,\"type\":\"shift.opened\",\"schema_version\":1,\"entity_uid\":\"" + new string('a', 32) + "\",\"user_uid\":null," +
                "\"occurred_at\":\"2026-11-26T09:00:00.120Z\",\"payload\":{\"opened_at\":\"2026-11-26T09:00:00.120Z\",\"opening_amount\":100},\"payload_sha256\":\"h\",\"status\":\"accepted\"}]," +
                "\"missing\":[[103,104]],\"confirmed_lost\":[],\"max_seq\":105,\"has_more\":false,\"next_after_seq\":101}") };
            var page = new HttpSyncTransport(h).GetReconcileEvents(Cred, 100, 200);
            Assert.Equal("https://crm-dev.notiki.kz/api/pos/v1/reconcile/events?after_seq=100&limit=200", h.Last.RequestUri.ToString());
            Assert.Contains("\"opened_at\":\"2026-11-26T09:00:00.120Z\"", page.Events[0].PayloadJson);
            Assert.Equal(103, page.Missing[0][0]);
            Assert.Equal(105, page.MaxSeq);
        }
    }
}
