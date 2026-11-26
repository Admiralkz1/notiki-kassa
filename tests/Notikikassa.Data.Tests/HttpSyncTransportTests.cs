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
                Last = request; LastBody = request.Content.ReadAsStringAsync().Result;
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
        }
    }
}
