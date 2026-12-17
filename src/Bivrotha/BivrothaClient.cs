// Server SDK for .NET. Mirrors sdk/go: consent is fail-closed (nothing is sent until
// SetConsent), and only events whose purpose is granted leave the process.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Bivrotha
{
    public sealed class Subject
    {
        public string? AccountId { get; set; }
        public string? AnonymousId { get; set; }
    }

    public sealed class Contact
    {
        public string? Email { get; set; }
        public string? Phone { get; set; }
    }

    /// <summary>One event. Null Purpose means <see cref="BivrothaClient.DefaultPurpose"/>.</summary>
    public sealed class Event
    {
        public string Name { get; set; } = "";
        public IDictionary<string, object?>? Props { get; set; }
        public Subject? Subject { get; set; }
        public string? Purpose { get; set; }
    }

    public sealed class BivrothaOptions
    {
        public string BaseUrl { get; set; } = "https://edge.bivrotha.com";
        public string? ApiKey { get; set; }
        public string? ClientId { get; set; }
        public string? ClientSecret { get; set; }
        /// <summary>When set, ApiKey is a property secret sent as X-Bivrotha-* headers.</summary>
        public string? PropertyId { get; set; }
        /// <summary>0 means 3; negative disables retries.</summary>
        public int MaxRetries { get; set; }
        public HttpClient? Http { get; set; }
        public Func<TimeSpan, CancellationToken, Task>? Sleep { get; set; }
    }

    /// <summary>One invalid request field from the API error shape.</summary>
    public sealed class FieldError
    {
        public string Path { get; }
        public string? Rule { get; }
        public FieldError(string path, string? rule) { Path = path; Rule = rule; }
    }

    /// <summary>
    /// Thrown for non-retryable (or exhausted) HTTP failures. Code, Fields, RequestId and Docs come from
    /// the API error shape {error, message, fields:[{path, rule}], requestId, docs}.
    /// </summary>
    public sealed class BivrothaException : Exception
    {
        public int Status { get; }
        public string Body { get; }
        public string Code { get; }
        public IReadOnlyList<FieldError> Fields { get; }
        public string? RequestId { get; }
        public string? Docs { get; }
        /// <summary>True for 408, 429 and 5xx.</summary>
        public bool Retryable => Status == 408 || Status == 429 || Status >= 500;

        public BivrothaException(int status, string body) : this(status, body ?? "", Parse(body)) { }

        private BivrothaException(int status, string body, JsonElement j)
            : base($"bivrotha: http {status} {CodeOf(status, j)}: {MessageOf(status, body, j)}")
        {
            Status = status;
            Body = body;
            Code = CodeOf(status, j);
            RequestId = Str(j, "requestId");
            Docs = Str(j, "docs");
            var fields = new List<FieldError>();
            if (j.ValueKind == JsonValueKind.Object && j.TryGetProperty("fields", out var fs) &&
                fs.ValueKind == JsonValueKind.Array)
                foreach (var f in fs.EnumerateArray())
                    if (Str(f, "path") is { } path) fields.Add(new FieldError(path, Str(f, "rule")));
            Fields = fields;
        }

        private static JsonElement Parse(string? body)
        {
            try { return JsonDocument.Parse(string.IsNullOrEmpty(body) ? "{}" : body).RootElement.Clone(); }
            catch (JsonException) { return default; } // not JSON: the body becomes the message
        }

        private static string? Str(JsonElement j, string name) =>
            j.ValueKind == JsonValueKind.Object && j.TryGetProperty(name, out var v) &&
            v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

        private static string CodeOf(int status, JsonElement j) =>
            Str(j, "error") ?? Str(j, "code") ?? $"http_{status}";

        private static string MessageOf(int status, string body, JsonElement j) =>
            Str(j, "message") ?? (body.Length > 0 ? body.Substring(0, Math.Min(body.Length, 500)) : CodeOf(status, j));
    }

    public sealed class BivrothaClient
    {
        public const string DefaultPurpose = "analytics";
        const string Sdk = "bivrotha-dotnet", SdkVersion = "0.1.0";
        static readonly Dictionary<string, string> Purposes = new Dictionary<string, string>
        {
            ["personalization"] = "PURPOSE_PERSONALIZATION", ["analytics"] = "PURPOSE_ANALYTICS",
            ["advertising"] = "PURPOSE_ADVERTISING", ["recommendations"] = "PURPOSE_RECOMMENDATIONS",
            ["measurement"] = "PURPOSE_MEASUREMENT", ["research"] = "PURPOSE_RESEARCH",
            ["security"] = "PURPOSE_SECURITY", ["clean_room"] = "PURPOSE_CLEAN_ROOM",
        };
        static readonly HttpClient SharedHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        static readonly Regex NonPhone = new Regex(@"[^\d+]");
        [ThreadStatic] static Random? rng;

        readonly BivrothaOptions o;
        readonly string baseUrl;
        readonly int maxRetries;
        readonly HttpClient http;
        readonly SemaphoreSlim tokenLock = new SemaphoreSlim(1, 1);
        string? jwt;
        DateTimeOffset jwtExp;
        volatile HashSet<string>? consent; // null = unset = denied

        public BivrothaClient(BivrothaOptions options)
        {
            o = options ?? throw new ArgumentNullException(nameof(options));
            if (string.IsNullOrEmpty(o.ApiKey) && (string.IsNullOrEmpty(o.ClientId) || string.IsNullOrEmpty(o.ClientSecret)))
                throw new ArgumentException("bivrotha: ApiKey or ClientId+ClientSecret required");
            baseUrl = o.BaseUrl.TrimEnd('/');
            maxRetries = o.MaxRetries == 0 ? 3 : Math.Max(0, o.MaxRetries);
            http = o.Http ?? SharedHttp;
        }

        /// <summary>Replaces the granted purposes. Until called, every send is dropped.</summary>
        public void SetConsent(params string[] purposes) => consent = new HashSet<string>(purposes);

        bool Allowed(string? p) => consent?.Contains(string.IsNullOrEmpty(p) ? DefaultPurpose : p!) == true;

        /// <summary>Lowercases/trims email and reduces phone to E.164-ish. The edge tokenises.</summary>
        public static Contact NormalizeContact(Contact c)
        {
            var output = new Contact();
            if (!string.IsNullOrEmpty(c.Email)) output.Email = c.Email!.Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(c.Phone))
            {
                var d = NonPhone.Replace(c.Phone!, "");
                if (d.StartsWith("+")) d = "+" + d.Substring(1).Replace("+", "");
                output.Phone = d;
            }
            return output;
        }

        /// <summary>UUIDv7 (the edge requires v7 event ids).</summary>
        public static string NewUuidV7()
        {
            var b = new byte[16];
            using (var r = RandomNumberGenerator.Create()) r.GetBytes(b);
            var ms = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (var i = 0; i < 6; i++) b[i] = (byte)(ms >> (8 * (5 - i)));
            b[6] = (byte)(b[6] & 0x0f | 0x70);
            b[8] = (byte)(b[8] & 0x3f | 0x80);
            var h = string.Concat(b.Select(x => x.ToString("x2")));
            return $"{h.Substring(0, 8)}-{h.Substring(8, 4)}-{h.Substring(12, 4)}-{h.Substring(16, 4)}-{h.Substring(20)}";
        }

        /// <summary>Returns false (nothing on the wire) when the purpose is not consented.
        /// The idempotency key is generated once and reused across retries.</summary>
        public async Task<bool> TrackAsync(Event e, CancellationToken ct = default)
        {
            if (!Allowed(e.Purpose)) return false;
            var id = NewUuidV7();
            await SendAsync(HttpMethod.Post, "/v1/events", Envelope(id, e.Name, e.Props, e.Subject, e.Purpose, null), id, ct).ConfigureAwait(false);
            return true;
        }

        /// <summary>Sends only consented events and returns how many.</summary>
        public async Task<int> BatchAsync(IEnumerable<Event> events, CancellationToken ct = default)
        {
            var items = events.Where(e => Allowed(e.Purpose))
                .Select(e => Envelope(NewUuidV7(), e.Name, e.Props, e.Subject, e.Purpose, null)).ToList();
            if (items.Count == 0) return 0;
            await SendAsync(HttpMethod.Post, "/v1/batch", new Dictionary<string, object?> { ["events"] = items }, NewUuidV7(), ct).ConfigureAwait(false);
            return items.Count;
        }

        /// <summary>Sends the normalised raw contact over TLS; the edge tokenises it.</summary>
        public async Task<bool> IdentifyAsync(Subject who, Contact? contact = null, IDictionary<string, object?>? traits = null, string? purpose = null, CancellationToken ct = default)
        {
            if (!Allowed(purpose)) return false;
            var ids = new List<object>();
            if (contact != null)
            {
                var n = NormalizeContact(contact);
                if (!string.IsNullOrEmpty(n.Email)) ids.Add(new Dictionary<string, object?> { ["kind"] = "email", ["value"] = n.Email });
                if (!string.IsNullOrEmpty(n.Phone)) ids.Add(new Dictionary<string, object?> { ["kind"] = "phone", ["value"] = n.Phone });
            }
            var id = NewUuidV7();
            await SendAsync(HttpMethod.Post, "/v1/identify", Envelope(id, "identify", traits, who, purpose, ids), id, ct).ConfigureAwait(false);
            return true;
        }

        public async Task<JsonElement> FeaturesAsync(string subject, IEnumerable<string> patterns, string purpose, CancellationToken ct = default)
        {
            var q = $"names={Uri.EscapeDataString(string.Join(",", patterns))}&purpose={Uri.EscapeDataString(purpose)}";
            return await SendAsync(HttpMethod.Get, $"/v1/profiles/{Uri.EscapeDataString(subject)}/features?{q}", null, null, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// The one recommend body (docs/recommendations.md). <paramref name="extra"/> carries the other fields
        /// as-is: strategy, itemId, segmentId, candidateIds, seenIds, filters, rules, fields.
        /// </summary>
        public Task<JsonElement> RecommendAsync(string? slot = null, string? catalog = null, string? subject = null,
            int limit = 0, string? purpose = null, IDictionary<string, object?>? extra = null,
            CancellationToken ct = default) =>
            SendAsync(HttpMethod.Post, "/v1/recommend",
                RecommendBody(slot, catalog, subject, limit, purpose, extra), null, ct);

        public static Dictionary<string, object?> RecommendBody(string? slot, string? catalog, string? subject,
            int limit, string? purpose, IDictionary<string, object?>? extra)
        {
            var body = new Dictionary<string, object?>();
            if (extra != null)
                foreach (var kv in extra)
                    if (kv.Value != null) body[kv.Key] = kv.Value;
            if (slot != null) body["slot"] = slot;
            if (catalog != null) body["catalog"] = catalog;
            if (subject != null) body["subject"] = subject;
            if (limit > 0) body["limit"] = limit;
            if (purpose != null) body["purpose"] = purpose;
            return body;
        }

        // Proto-JSON event.v1.Envelope. The scoped id falls back to anonymous/account id, then the event id.
        static Dictionary<string, object?> Envelope(string id, string name, IDictionary<string, object?>? props, Subject? who, string? purpose, List<object>? ids)
        {
            purpose = string.IsNullOrEmpty(purpose) ? DefaultPurpose : purpose!;
            if (Purposes.TryGetValue(purpose, out var p)) purpose = p;
            var subject = new Dictionary<string, object?>();
            var scoped = !string.IsNullOrEmpty(who?.AnonymousId) ? who!.AnonymousId : !string.IsNullOrEmpty(who?.AccountId) ? who!.AccountId : id;
            subject["propertyIdScoped"] = scoped;
            if (!string.IsNullOrEmpty(who?.AccountId)) subject["accountId"] = who!.AccountId;
            if (ids != null && ids.Count > 0) subject["identifiers"] = ids;
            var env = new Dictionary<string, object?>
            {
                ["eventId"] = id, ["eventName"] = name, ["schemaVersion"] = 1,
                ["occurredAt"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
                ["subject"] = subject, ["purposes"] = new[] { purpose },
                ["provenance"] = new Dictionary<string, object?> { ["sdk"] = Sdk, ["sdkVersion"] = SdkVersion },
            };
            if (props != null && props.Count > 0) env["attributes"] = props;
            return env;
        }

        async Task<string> TokenAsync(CancellationToken ct)
        {
            if (!string.IsNullOrEmpty(o.ApiKey)) return o.ApiKey!;
            await tokenLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (jwt != null && jwtExp - DateTimeOffset.UtcNow > TimeSpan.FromSeconds(30)) return jwt;
                var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials", ["client_id"] = o.ClientId!, ["client_secret"] = o.ClientSecret!,
                });
                using var res = await http.PostAsync(baseUrl + "/v1/oauth/token", form, ct).ConfigureAwait(false);
                var raw = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                if ((int)res.StatusCode >= 300) throw new BivrothaException((int)res.StatusCode, "token request failed");
                using var doc = JsonDocument.Parse(raw);
                jwt = doc.RootElement.GetProperty("access_token").GetString();
                jwtExp = DateTimeOffset.UtcNow.AddSeconds(doc.RootElement.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 0);
                return jwt!;
            }
            finally { tokenLock.Release(); }
        }

        async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, string? idem, CancellationToken ct)
        {
            var payload = body == null ? null : JsonSerializer.Serialize(body);
            for (var attempt = 0; ; attempt++)
            {
                var last = attempt >= maxRetries;
                int status;
                string raw;
                try
                {
                    (status, raw) = await OnceAsync(method, path, payload, idem, ct).ConfigureAwait(false);
                }
                catch (Exception) when (!last && !ct.IsCancellationRequested) { await Backoff(attempt, ct).ConfigureAwait(false); continue; }
                if (status < 300)
                {
                    if (raw.Length == 0 || status == 204) return default;
                    using var doc = JsonDocument.Parse(raw);
                    return doc.RootElement.Clone();
                }
                if (!(status == 429 || status >= 500) || last) throw new BivrothaException(status, raw);
                await Backoff(attempt, ct).ConfigureAwait(false);
            }
        }

        Task Backoff(int attempt, CancellationToken ct)
        {
            var r = rng ??= new Random(Guid.NewGuid().GetHashCode());
            var ms = r.NextDouble() * Math.Min(5000, 100 * Math.Pow(2, attempt));
            return (o.Sleep ?? Task.Delay)(TimeSpan.FromMilliseconds(ms), ct);
        }

        async Task<(int, string)> OnceAsync(HttpMethod method, string path, string? payload, string? idem, CancellationToken ct)
        {
            using var req = new HttpRequestMessage(method, baseUrl + path);
            if (!string.IsNullOrEmpty(o.PropertyId))
            {
                req.Headers.TryAddWithoutValidation("x-bivrotha-property", o.PropertyId);
                req.Headers.TryAddWithoutValidation("x-bivrotha-secret", o.ApiKey);
            }
            else req.Headers.TryAddWithoutValidation("authorization", "Bearer " + await TokenAsync(ct).ConfigureAwait(false));
            if (payload != null) req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            if (idem != null) req.Headers.TryAddWithoutValidation("idempotency-key", idem);
            using var res = await http.SendAsync(req, ct).ConfigureAwait(false);
            return ((int)res.StatusCode, await res.Content.ReadAsStringAsync().ConfigureAwait(false));
        }
    }
}
