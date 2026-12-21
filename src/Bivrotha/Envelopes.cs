using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Bivrotha
{
    /// <summary>One signed envelope; Type is "&lt;product&gt;.&lt;object&gt;.&lt;verb&gt;" or an unlisted type a source rule maps.</summary>
    public class SignedEnvelope
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("type")] public string Type { get; set; } = "";
        [JsonPropertyName("occurred_at")] public string OccurredAt { get; set; } = "";
        /// <summary>Absent only for an envelope a catalog rule writes as a context fact (a campaign send or cost).</summary>
        [JsonPropertyName("person")] public EnvelopePerson? Person { get; set; }
        [JsonPropertyName("org")] public EnvelopeOrg? Org { get; set; }
        /// <summary>The consent receipt the sender holds for the person.</summary>
        [JsonPropertyName("consent_ref")] public string? ConsentRef { get; set; }
        /// <summary>The link, referral or campaign tracking id behind the event. Never an identity key, and not the handoff Network ID.</summary>
        [JsonPropertyName("attribution_id")] public string? AttributionId { get; set; }
        /// <summary>The deprecated old name of <see cref="AttributionId"/>, still read; send AttributionId.</summary>
        [JsonPropertyName("network_id")] public string? NetworkId { get; set; }
        [JsonPropertyName("purposes")] public List<string>? Purposes { get; set; }
        [JsonPropertyName("context")] public Dictionary<string, object?>? Context { get; set; }
        [JsonPropertyName("data")] public Dictionary<string, object?>? Data { get; set; }
    }

    /// <summary>The person an envelope is about.</summary>
    public class EnvelopePerson
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("anonymous_id")] public string? AnonymousId { get; set; }
        [JsonPropertyName("email")] public string? Email { get; set; }
        [JsonPropertyName("email_verified")] public bool? EmailVerified { get; set; }
    }

    /// <summary>The sender's own organization id and name.</summary>
    public class EnvelopeOrg
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("name")] public string? Name { get; set; }
    }

    /// <summary>What became of one envelope of a batch.</summary>
    public class EnvelopeResult
    {
        public string Id { get; set; } = "";
        /// <summary>accepted, ignored or invalid.</summary>
        public string Status { get; set; } = "";
        public int Events { get; set; }
        public string? Error { get; set; }
        /// <summary>"anonymous" when the consent lane counted the event and did not profile it.</summary>
        public string? Lane { get; set; }
        public string? Reason { get; set; }
    }

    /// <summary>Sending signed envelopes to a connector source.</summary>
    public static class Envelopes
    {
        /// <summary>The most envelopes one request carries (the edge answers 400 too_many past it).</summary>
        public const int MaxBatch = 100;

        static readonly HttpClient Shared = new HttpClient();
        static readonly JsonSerializerOptions Json = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

        /// <summary>
        /// Sends 1 to <see cref="MaxBatch"/> envelopes to a connector source (the ingestUrl of POST /integrations),
        /// signed with the source's secret. A batch is not atomic: read the per-item results, one per envelope in
        /// request order. A single envelope the consent lane did not keep comes back with Lane "anonymous". A refused
        /// request (401, 400 too_many) throws <see cref="BivrothaException"/>; an empty or oversized batch is refused
        /// without a request. A null client is a shared HttpClient and a null now the current time.
        /// </summary>
        public static async Task<IReadOnlyList<EnvelopeResult>> SendEnvelopesAsync(string ingestUrl, string secret,
            IReadOnlyList<SignedEnvelope> envelopes, HttpClient? client = null, DateTimeOffset? now = null, CancellationToken ct = default)
        {
            if (envelopes == null || envelopes.Count == 0 || envelopes.Count > MaxBatch)
                throw new BivrothaException(400, JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["error"] = "too_many",
                    ["message"] = $"a batch holds 1 to {MaxBatch} envelopes, got {envelopes?.Count ?? 0}",
                }));
            var body = envelopes.Count == 1 ? JsonSerializer.Serialize(envelopes[0], Json) : JsonSerializer.Serialize(envelopes, Json);
            using var req = new HttpRequestMessage(HttpMethod.Post, ingestUrl);
            req.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
            req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            req.Headers.TryAddWithoutValidation(Webhook.SignatureHeader, Webhook.Sign(secret, body, (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds()));
            using var res = await (client ?? Shared).SendAsync(req, ct).ConfigureAwait(false);
            var raw = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (raw.Length > 1 << 20) raw = raw.Substring(0, 1 << 20);
            var status = (int)res.StatusCode;
            if (status < 200 || status > 299) throw BivrothaException.From(status, raw);
            JsonElement answer = default;
            try { answer = JsonDocument.Parse(raw).RootElement; } catch (JsonException) { } // an unreadable 2xx body is an answer with nothing in it
            if (answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("results", out var rs) && rs.ValueKind == JsonValueKind.Array)
                return rs.EnumerateArray().Select(r => new EnvelopeResult
                {
                    Id = J.Str(r, "id") ?? "", Status = J.Str(r, "status") ?? "", Events = J.Int(r, "events"),
                    Error = J.Str(r, "error"), Lane = J.Str(r, "lane"), Reason = J.Str(r, "reason"),
                }).ToList();
            var one = new EnvelopeResult { Id = envelopes[0].Id, Status = "accepted", Events = J.Int(answer, "accepted") };
            if (answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("warnings", out var w) && w.ValueKind == JsonValueKind.Array && w.GetArrayLength() > 0)
            {
                one.Lane = "anonymous";
                one.Reason = J.Str(w[0], "code");
            }
            return new[] { one };
        }
    }
}
