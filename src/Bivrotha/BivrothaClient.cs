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
    /// <summary>
    /// One entry of the <c>sizes</c> preference (PF-72): a size in one garment domain. At most 100
    /// entries, none twice. Domain is shoes (or footwear), tops, bottoms, dresses or outerwear; Value is
    /// the size as written in its system (1 to 32 characters); System is us, uk, eu, fr, it, jp, au,
    /// intl, alpha, cm, in or mondopoint (without one the catalog's or org's system is assumed); Scale
    /// is mens, womens, kids or unisex. Width and Length are kept, not compared.
    /// </summary>
    public sealed class SizeEntry
    {
        public string Domain { get; set; } = "";
        public string Value { get; set; } = "";
        public string? System { get; set; }
        public string? Scale { get; set; }
        public string? Width { get; set; }
        public string? Length { get; set; }

        public Dictionary<string, object?> ToWire()
        {
            var o = new Dictionary<string, object?> { ["domain"] = Domain, ["value"] = Value };
            if (System != null) o["system"] = System;
            if (Scale != null) o["scale"] = Scale;
            if (Width != null) o["width"] = Width;
            if (Length != null) o["length"] = Length;
            return o;
        }
    }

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
        /// <summary>
        /// W3C trace context (DX-107) for this event, sent as its top-level traceparent. Wins over
        /// <see cref="BivrothaOptions.Traceparent"/>; an invalid value is not sent (the event still is).
        /// </summary>
        public string? Traceparent { get; set; }
    }

    public sealed class BivrothaOptions
    {
        /// <summary>Default BIVROTHA_EDGE_URL, else https://edge.bivrotha.com.</summary>
        public string BaseUrl { get; set; } =
            BivrothaClient.EnvDefault("EDGE_URL") ?? "https://edge.bivrotha.com";
        public string? ApiKey { get; set; }
        public string? ClientId { get; set; }
        public string? ClientSecret { get; set; }
        /// <summary>When set, ApiKey is a property secret sent as X-Bivrotha-* headers.</summary>
        public string? PropertyId { get; set; }
        /// <summary>0 means 3; negative disables retries.</summary>
        public int MaxRetries { get; set; }
        public HttpClient? Http { get; set; }
        public Func<TimeSpan, CancellationToken, Task>? Sleep { get; set; }
        /// <summary>Client-credentials endpoint (the management app, not the edge).</summary>
        public string TokenUrl { get; set; } = BivrothaClient.DefaultTokenUrl;
        /// <summary>How long the flag ruleset is cached before an ETag re-read; default 30 s.</summary>
        public TimeSpan FlagsTtl { get; set; } = TimeSpan.FromSeconds(30);
        /// <summary>Overrides the property environment in the flag document; also the data space of management calls (?environment=, prod is not sent).</summary>
        public string? Environment { get; set; }
        /// <summary>Keeps sends that fail transiently in an outbox file here, replayed in order.</summary>
        public string? OfflineDir { get; set; }
        /// <summary>Sent as ?orgId on management calls, for tokens that reach several orgs; default BIVROTHA_ORG.</summary>
        public string? Org { get; set; }
        /// <summary>
        /// Called per event for the traceparent of the current request (read it from the incoming request's
        /// header); used when the event has none of its own. An invalid value is not sent, and a throwing
        /// function sends none.
        /// </summary>
        public Func<string?>? Traceparent { get; set; }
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
    /// the API error shape {error, message, fields:[{path, rule}], requestId, docs, retryable, retryAfter}.
    /// </summary>
    public class BivrothaException : Exception
    {
        public int Status { get; }
        public string Body { get; }
        public string Code { get; }
        public IReadOnlyList<FieldError> Fields { get; }
        public string? RequestId { get; }
        public string? Docs { get; }
        readonly bool? bodyRetryable;
        /// <summary>
        /// The body's retryable when the server sent it, else true for 408, 429 and 5xx. Never "erase_rate_limited":
        /// that 429 is the key's hourly cap on erasures, so it is thrown at once with <see cref="RetryAfter"/> set.
        /// </summary>
        public bool Retryable => Code != "erase_rate_limited" && Code != "quota_exceeded" && (bodyRetryable ?? (Status == 408 || Status == 429 || Status >= 500));
        /// <summary>Seconds to wait before trying again: the Retry-After header, else the body's retryAfter; 0 when neither.</summary>
        public int RetryAfter { get; internal set; }

        public BivrothaException(int status, string body) : this(status, body ?? "", Parse(body), null) { }

        private protected BivrothaException(int status, string body, JsonElement j, string? code)
            : base($"bivrotha: http {status} {code ?? CodeOf(status, j)}: {MessageOf(status, body, j)}")
        {
            Status = status;
            Body = body;
            Code = code ?? CodeOf(status, j);
            RequestId = Str(j, "requestId");
            Docs = Str(j, "docs");
            if (j.ValueKind == JsonValueKind.Object)
            {
                if (j.TryGetProperty("retryable", out var rt) &&
                    (rt.ValueKind == JsonValueKind.True || rt.ValueKind == JsonValueKind.False))
                    bodyRetryable = rt.GetBoolean();
                if (j.TryGetProperty("retryAfter", out var ra) && ra.ValueKind == JsonValueKind.Number &&
                    ra.GetDouble() > 0)
                    RetryAfter = (int)Math.Ceiling(ra.GetDouble());
            }
            var fields = new List<FieldError>();
            if (j.ValueKind == JsonValueKind.Object && j.TryGetProperty("fields", out var fs) &&
                fs.ValueKind == JsonValueKind.Array)
                foreach (var f in fs.EnumerateArray())
                    if (Str(f, "path") is { } path) fields.Add(new FieldError(path, Str(f, "rule")));
            Fields = fields;
        }

        /// <summary>The typed exception for an error response: 402 plan_upgrade_required, 400 invalid_cursor, 403.</summary>
        public static BivrothaException From(int status, string body, int? retryAfter = null)
        {
            var e = Typed(status, body ?? "");
            if (retryAfter is > 0) e.RetryAfter = retryAfter.Value;
            return e;
        }

        /// <summary>An error the SDK raises itself (for example job_wait_timeout, status 0).</summary>
        internal static BivrothaException Coded(int status, string code, string message) =>
            new BivrothaException(status, message, default, code);

        private static BivrothaException Typed(int status, string body)
        {
            var j = Parse(body);
            if (status == 402 && Str(j, "error") == "plan_upgrade_required") return new PlanUpgradeRequiredException(status, body, j);
            if (status == 429 && Str(j, "error") == "quota_exceeded") return new QuotaExceededException(status, body, j);
            var e = new BivrothaException(status, body, j, null);
            if (status == 400 && e.Fields.Any(f => f.Rule == "invalid_cursor")) return new InvalidCursorException(status, body, j);
            if (status == 403) return new ForbiddenException(status, body, j);
            return e;
        }

        private static JsonElement Parse(string? body)
        {
            try { return JsonDocument.Parse(string.IsNullOrEmpty(body) ? "{}" : body).RootElement.Clone(); }
            catch (JsonException) { return default; } // not JSON: the body becomes the message
        }

        private protected static string? Str(JsonElement j, string name) =>
            j.ValueKind == JsonValueKind.Object && j.TryGetProperty(name, out var v) &&
            v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

        private static string CodeOf(int status, JsonElement j) =>
            Str(j, "error") ?? Str(j, "code") ?? $"http_{status}";

        private static string MessageOf(int status, string body, JsonElement j) =>
            Str(j, "message") ?? (body.Length > 0 ? body.Substring(0, Math.Min(body.Length, 500)) : CodeOf(status, j));
    }

    /// <summary>402 plan_upgrade_required: the feature needs <see cref="RequiredPlan"/>.</summary>
    public sealed class PlanUpgradeRequiredException : BivrothaException
    {
        public string? RequiredPlan { get; }
        public string? Feature { get; }
        internal PlanUpgradeRequiredException(int status, string body, JsonElement j) : base(status, body, j, null)
        {
            RequiredPlan = Str(j, "requiredPlan");
            Feature = Str(j, "feature");
        }
    }

    /// <summary>429 quota_exceeded: the plan's quota on <see cref="Meter"/> is used up until <see cref="ResetsAt"/>. Never retried; <see cref="BivrothaException.RetryAfter"/> is the seconds to the reset.</summary>
    public sealed class QuotaExceededException : BivrothaException
    {
        public string? Meter { get; }
        /// <summary>"plan" or "dev_allowance".</summary>
        public string? Scope { get; }
        public long? Limit { get; }
        public long? Used { get; }
        /// <summary>RFC 3339 instant the meter starts again.</summary>
        public string? ResetsAt { get; }
        public string? UpgradeUrl { get; }
        internal QuotaExceededException(int status, string body, JsonElement j) : base(status, body, j, null)
        {
            Meter = Str(j, "meter");
            Scope = Str(j, "scope");
            Limit = Int(j, "limit");
            Used = Int(j, "used");
            ResetsAt = Str(j, "resetsAt");
            UpgradeUrl = Str(j, "upgradeUrl");
        }
        static long? Int(JsonElement j, string name) =>
            j.ValueKind == JsonValueKind.Object && j.TryGetProperty(name, out var v) &&
            v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;
    }

    /// <summary>400 whose fields carry rule invalid_cursor: restart the list without a cursor. Code "invalid_cursor".</summary>
    public sealed class InvalidCursorException : BivrothaException
    {
        internal InvalidCursorException(int status, string body, JsonElement j) : base(status, body, j, "invalid_cursor") { }
    }

    /// <summary>403; Code keeps the API code, e.g. "server_only", "forbidden".</summary>
    public sealed class ForbiddenException : BivrothaException
    {
        internal ForbiddenException(int status, string body, JsonElement j) : base(status, body, j, null) { }
    }

    public sealed partial class BivrothaClient
    {
        public const string DefaultPurpose = "analytics";
        /// <summary>Client credentials are exchanged at the management app, not the edge (C7).</summary>
        public const string DefaultTokenUrl = "https://app.bivrotha.com/api/oauth/token";
        const string Sdk = "bivrotha-dotnet", SdkVersion = "0.5.0";
        static readonly Dictionary<string, string> Purposes = new Dictionary<string, string>
        {
            ["personalization"] = "PURPOSE_PERSONALIZATION", ["analytics"] = "PURPOSE_ANALYTICS",
            ["advertising"] = "PURPOSE_ADVERTISING", ["recommendations"] = "PURPOSE_RECOMMENDATIONS",
            ["measurement"] = "PURPOSE_MEASUREMENT", ["research"] = "PURPOSE_RESEARCH",
            ["security"] = "PURPOSE_SECURITY", ["clean_room"] = "PURPOSE_CLEAN_ROOM",
        };
        static readonly HttpClient SharedHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        static readonly Regex NonPhone = new Regex(@"[^\d+]");
        static readonly Regex Traceparent = new Regex(@"^[0-9a-f]{2}-([0-9a-f]{32})-([0-9a-f]{16})-[0-9a-f]{2}\z");
        static readonly byte[] DnsNamespace = { 0x6b, 0xa7, 0xb8, 0x10, 0x9d, 0xad, 0x11, 0xd1, 0x80, 0xb4, 0x00, 0xc0, 0x4f, 0xd4, 0x30, 0xc8 };
        [ThreadStatic] static Random? rng;

        readonly BivrothaOptions o;
        readonly string baseUrl;
        readonly int maxRetries;
        readonly HttpClient http;
        readonly SemaphoreSlim tokenLock = new SemaphoreSlim(1, 1);
        string? jwt;
        DateTimeOffset jwtExp;
        volatile HashSet<string>? consent; // null = unset = denied
        // flags by key, environment, etag, fetched at
        volatile FlagCache? flags;
        readonly HashSet<string> exposed = new HashSet<string>();
        readonly SemaphoreSlim outboxLock = new SemaphoreSlim(1, 1);

        sealed class FlagCache
        {
            public Dictionary<string, JsonElement> Flags = new Dictionary<string, JsonElement>();
            public string? Env;
            public string Etag = "";
            public DateTimeOffset At;
        }

        string? Outbox => string.IsNullOrEmpty(o.OfflineDir) ? null : System.IO.Path.Combine(o.OfflineDir!, "bivrotha-outbox.jsonl");

        /// <summary>
        /// The variables the CLI, the MCP server and every server SDK share (CLI-1): BIVROTHA_name
        /// wins; NET_name is the deprecated pre-rename spelling. Empty counts as unset.
        /// </summary>
        public static string? EnvDefault(string name, Func<string, string?>? env = null)
        {
            env ??= Environment.GetEnvironmentVariable;
            var keys = name == "TOKEN"
                ? new[] { "BIVROTHA_TOKEN", "NET_TOKEN", "NET_API_TOKEN" }
                : new[] { "BIVROTHA_" + name, "NET_" + name };
            foreach (var k in keys)
            {
                var v = env(k);
                if (!string.IsNullOrEmpty(v)) return v;
            }
            return null;
        }

        /// <summary>
        /// Unset ApiKey and PropertyId come from BIVROTHA_API_KEY and BIVROTHA_PROPERTY_ID.
        /// </summary>
        public BivrothaClient() : this(new BivrothaOptions()) { }

        public BivrothaClient(BivrothaOptions options)
        {
            o = options ?? throw new ArgumentNullException(nameof(options));
            if (string.IsNullOrEmpty(o.ApiKey) && string.IsNullOrEmpty(o.ClientId))
                o.ApiKey = EnvDefault("API_KEY");
            if (string.IsNullOrEmpty(o.PropertyId)) o.PropertyId = EnvDefault("PROPERTY_ID");
            if (string.IsNullOrEmpty(o.Org)) o.Org = EnvDefault("ORG");
            if (string.IsNullOrEmpty(o.ApiKey) && (string.IsNullOrEmpty(o.ClientId) || string.IsNullOrEmpty(o.ClientSecret)))
                throw new ArgumentException("bivrotha: ApiKey or ClientId+ClientSecret required");
            // Credential kind by prefix (DX-11): a server SDK takes a bvk_ secret key. Never prints the key.
            if (!string.IsNullOrEmpty(o.ApiKey) && !o.ApiKey!.StartsWith("bvk_", StringComparison.Ordinal))
                Console.Error.WriteLine("bivrotha: ApiKey: expected a bvk_ secret key");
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
            return Hyphenate(b);
        }

        static string Hyphenate(byte[] b)
        {
            var h = string.Concat(b.Select(x => x.ToString("x2")));
            return $"{h.Substring(0, 8)}-{h.Substring(8, 4)}-{h.Substring(12, 4)}-{h.Substring(16, 4)}-{h.Substring(20)}";
        }

        // RFC 4122 name-based UUID, version 5: SHA-1 of the namespace bytes followed by the name.
        static byte[] Uuid5(byte[] ns, string name)
        {
            var nm = Encoding.UTF8.GetBytes(name);
            var buf = new byte[16 + nm.Length];
            Buffer.BlockCopy(ns, 0, buf, 0, 16);
            Buffer.BlockCopy(nm, 0, buf, 16, nm.Length);
            byte[] hash;
            using (var sha = SHA1.Create()) hash = sha.ComputeHash(buf);
            var id = new byte[16];
            Array.Copy(hash, id, 16);
            id[6] = (byte)(id[6] & 0x0f | 0x50);
            id[8] = (byte)(id[8] & 0x3f | 0x80);
            return id;
        }

        /// <summary>
        /// A deterministic event id (EV-18): a UUIDv5 whose namespace is UUIDv5(DNS namespace, <paramref name="ns"/>)
        /// and whose name is <paramref name="parts"/> joined with U+001F, as UTF-8. Use the ids of the fact itself as
        /// the parts (<c>EventIdFrom("orders", "shop-1", "o-1")</c>), so every system that reports the fact derives
        /// the same id (the first send is accepted, the others come back duplicate). Parts must not contain U+001F.
        /// </summary>
        public static string EventIdFrom(string ns, params string[] parts)
        {
            if (string.IsNullOrEmpty(ns)) throw new ArgumentException("eventIdFrom: namespace must be a non-empty string", nameof(ns));
            return Hyphenate(Uuid5(Uuid5(DnsNamespace, ns), string.Join("\u001f", parts ?? new string[0])));
        }

        /// <summary>
        /// The value when it is valid W3C trace context (lowercase hex, version not ff, trace and parent ids not
        /// all zero), else null. The edge drops an invalid traceparent with a warning, so only a valid one is sent.
        /// </summary>
        public static string? ValidTraceparent(string? v)
        {
            var m = v == null ? null : Traceparent.Match(v);
            if (m == null || !m.Success || v!.StartsWith("ff-", StringComparison.Ordinal) ||
                m.Groups[1].Value.Trim('0').Length == 0 || m.Groups[2].Value.Trim('0').Length == 0) return null;
            return v;
        }

        /// <summary>The first valid traceparent of the candidates, else null.</summary>
        public static string? PickTraceparent(params string?[] candidates) =>
            candidates.Select(ValidTraceparent).FirstOrDefault(c => c != null);

        string? TraceFor(string? perEvent)
        {
            string? fromOption = null;
            try { fromOption = o.Traceparent?.Invoke(); }
            catch (Exception) { } // a throwing option sends none
            return PickTraceparent(perEvent, fromOption);
        }

        /// <summary>Returns false (nothing on the wire) when the purpose is not consented.
        /// The idempotency key is generated once and reused across retries.</summary>
        public async Task<bool> TrackAsync(Event e, CancellationToken ct = default)
        {
            if (!Allowed(e.Purpose)) return false;
            var id = NewUuidV7();
            await DeliverAsync(Routes.Events, Envelope(id, e.Name, e.Props, e.Subject, e.Purpose, null, TraceFor(e.Traceparent)), id, ct).ConfigureAwait(false);
            return true;
        }

        /// <summary>The wait option of <see cref="TrackAsync(Event, WaitOptions, CancellationToken)"/> (EV-19): timeoutMs 100 to 10000, 0 for the edge's default.</summary>
        public static WaitOptions WaitProcessed(int timeoutMs = 0)
        {
            if (timeoutMs < 0) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
            return new WaitOptions(timeoutMs);
        }

        /// <summary>
        /// Sends now (never queued offline) and waits for the event to be processed: POST /v1/events?wait=processed.
        /// Resolves the event's fate; Reached false with a queued fate means the wait ran out, not that it failed.
        /// null without consent (nothing sent). Keep the HttpClient timeout above the wait.
        /// </summary>
        public async Task<WaitedWrite?> TrackAsync(Event e, WaitOptions wait, CancellationToken ct = default)
        {
            if (!Allowed(e.Purpose)) return null;
            var id = NewUuidV7();
            var r = await SendAsync(HttpMethod.Post, Routes.Events + wait.Query,
                Envelope(id, e.Name, e.Props, e.Subject, e.Purpose, null, TraceFor(e.Traceparent)), id, ct).ConfigureAwait(false);
            return new WaitedWrite(Receipts.From(r));
        }

        /// <summary>Sends only consented events and returns how many.</summary>
        public async Task<int> BatchAsync(IEnumerable<Event> events, CancellationToken ct = default) =>
            (await BatchCoreAsync(events, null, ct).ConfigureAwait(false)).Sent;

        /// <summary>
        /// Like <see cref="BatchAsync(IEnumerable{Event}, CancellationToken)"/> with <see cref="BatchOptions"/> (atomic,
        /// defaults sent once) and the receipts back: counters, Replayed (a retry of a request that already landed),
        /// PayloadMismatches and per-event duplicate details. null when no event was consented.
        /// </summary>
        public async Task<Receipts?> BatchAsync(IEnumerable<Event> events, BatchOptions options, CancellationToken ct = default)
        {
            var (sent, raw) = await BatchCoreAsync(events, options ?? new BatchOptions(), ct).ConfigureAwait(false);
            return sent == 0 ? null : Receipts.From(raw);
        }

        async Task<(int Sent, JsonElement Raw)> BatchCoreAsync(IEnumerable<Event> events, BatchOptions? options, CancellationToken ct)
        {
            var items = events.Where(e => Allowed(e.Purpose))
                .Select(e => Envelope(NewUuidV7(), e.Name, e.Props, e.Subject, e.Purpose, null, TraceFor(e.Traceparent))).ToList();
            if (items.Count == 0) return (0, default);
            var body = new Dictionary<string, object?> { ["events"] = items };
            if (options?.Defaults != null) body["defaults"] = DefaultsBody(options.Defaults);
            var raw = await DeliverAsync(Routes.Batch + (options?.Atomic == true ? "?atomic=1" : ""), body, NewUuidV7(), ct).ConfigureAwait(false);
            return (items.Count, raw);
        }

        static Dictionary<string, object?> DefaultsBody(BatchDefaults d)
        {
            var w = new Dictionary<string, object?>();
            if (d.Subject != null)
            {
                var s = new Dictionary<string, object?>();
                if (!string.IsNullOrEmpty(d.Subject.AnonymousId)) s["propertyIdScoped"] = d.Subject.AnonymousId;
                if (!string.IsNullOrEmpty(d.Subject.AccountId)) s["accountId"] = d.Subject.AccountId;
                w["subject"] = s;
            }
            if (d.Purposes != null) w["purposes"] = d.Purposes.Select(p => Purposes.TryGetValue(p, out var x) ? x : p).ToList();
            if (d.Context != null) w["context"] = d.Context;
            if (d.SentAt != null) w["sentAt"] = d.SentAt;
            if (d.ConsentRef != null) w["consentRef"] = d.ConsentRef;
            if (d.Provenance != null) w["provenance"] = d.Provenance;
            if (d.Test != null) w["test"] = d.Test;
            return w;
        }

        static readonly System.Text.Encodings.Web.JavaScriptEncoder Relaxed = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

        // JSON with object keys sorted at every level, so equal values always give equal text.
        static string Canonical(JsonElement v) =>
            v.ValueKind == JsonValueKind.Object
                ? "{" + string.Join(",", v.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
                    .Select(p => JsonSerializer.Serialize(p.Name, new JsonSerializerOptions { Encoder = Relaxed }) + ":" + Canonical(p.Value))) + "}"
                : v.ValueKind == JsonValueKind.Array ? "[" + string.Join(",", v.EnumerateArray().Select(Canonical)) + "]"
                : v.ValueKind == JsonValueKind.String ? JsonSerializer.Serialize(v.GetString(), new JsonSerializerOptions { Encoder = Relaxed })
                : v.GetRawText();

        static string ImportEventId(ImportEvent e, string at)
        {
            var subject = new Dictionary<string, object?>();
            if (!string.IsNullOrEmpty(e.Subject?.AccountId)) subject["accountId"] = e.Subject!.AccountId;
            if (!string.IsNullOrEmpty(e.Subject?.AnonymousId)) subject["anonymousId"] = e.Subject!.AnonymousId;
            return EventIdFrom("bivrotha.import", e.Name, at,
                Canonical(JsonSerializer.SerializeToElement(subject)),
                Canonical(JsonSerializer.SerializeToElement(e.Props ?? new Dictionary<string, object?>())));
        }

        /// <summary>
        /// Imports historical events with their real timestamps (POST /v1/import; property secret or bearer only),
        /// 1000 per request. A row without an EventId gets one derived from its name, time, subject and props, so
        /// running the same file again sends the same ids and every row comes back duplicate (Replayed true). Two
        /// rows that say exactly the same are one event: give them an EventId to keep both. The result adds up
        /// the counters of every chunk; Skipped counts events whose purpose is not consented.
        /// </summary>
        public async Task<ImportResult> ImportAsync(IEnumerable<ImportEvent> events, BatchOptions? options = null,
            CancellationToken ct = default)
        {
            var all = events.ToList();
            var items = all.Where(e => Allowed(e.Purpose)).ToList();
            var total = new ImportResult { Skipped = all.Count - items.Count };
            var query = new List<string>();
            if (options?.Atomic == true) query.Add("atomic=1");
            if (!string.IsNullOrEmpty(options?.Effects)) query.Add("effects=" + Uri.EscapeDataString(options!.Effects!));
            var path = Routes.BulkImport + (query.Count > 0 ? "?" + string.Join("&", query) : "");
            int chunks = 0, replayed = 0;
            for (var i = 0; i < items.Count; i += 1000)
            {
                var chunk = items.Skip(i).Take(1000).Select(e =>
                {
                    var at = e.OccurredAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
                    return Envelope(string.IsNullOrEmpty(e.EventId) ? ImportEventId(e, at) : e.EventId!, e.Name, e.Props,
                        e.Subject, e.Purpose, null, TraceFor(null), at);
                }).ToList();
                var body = new Dictionary<string, object?> { ["events"] = chunk };
                if (options?.Defaults != null) body["defaults"] = DefaultsBody(options.Defaults);
                var r = await DeliverAsync(path, body, NewUuidV7(), ct).ConfigureAwait(false);
                total.Add(r);
                total.PayloadMismatches += J.Int(r, "payloadMismatches");
                chunks++;
                if (J.Bool(r, "replayed") == true) replayed++;
            }
            total.Replayed = chunks > 0 && replayed == chunks;
            return total;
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
            await DeliverAsync(Routes.Identify, Envelope(id, "identify", traits, who, purpose, ids, TraceFor(null)), id, ct).ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Withdraws purposes (all when null) for subject: collection stops and derived data is dropped.
        /// erase also deletes the subject's raw events, like a deletion request.
        /// </summary>
        public Task<JsonElement> RevokeAsync(string subject, IEnumerable<string>? purposes = null, bool erase = false,
            CancellationToken ct = default)
        {
            var body = new Dictionary<string, object?> { ["subject"] = subject };
            if (purposes != null) body["purposes"] = purposes.Select(p => Purposes.TryGetValue(p, out var w) ? w : p).ToList();
            if (erase) body["erase"] = true;
            return SendAsync(HttpMethod.Post, Routes.ConsentRevoke, body, NewUuidV7(), ct);
        }

        /// <summary>Stored consent of the person the subject belongs to: GET /v1/consent/{subject} (all linked ids).</summary>
        public Task<JsonElement> GetConsentAsync(string subject, CancellationToken ct = default) =>
            SendAsync(HttpMethod.Get, Routes.Consent.Replace("{subject}", Uri.EscapeDataString(subject)), null, null, ct);

        static bool Transient(Exception e) => !(e is BivrothaException b) || b.Retryable;

        // POST with retries; with OfflineDir a transient failure is kept on disk (with its idempotency
        // key, so a replay never double-counts) instead of thrown.
        async Task<JsonElement> DeliverAsync(string path, object body, string idem, CancellationToken ct)
        {
            JsonElement answer;
            try
            {
                answer = await SendAsync(HttpMethod.Post, path, body, idem, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (Outbox != null && Transient(e) && !ct.IsCancellationRequested)
            {
                var line = JsonSerializer.Serialize(new Dictionary<string, object?> { ["path"] = path, ["body"] = body, ["idem"] = idem });
                await outboxLock.WaitAsync(ct).ConfigureAwait(false);
                try { System.IO.File.AppendAllText(Outbox!, line + "\n"); }
                finally { outboxLock.Release(); }
                return default; // kept for later: no receipts yet
            }
            if (Outbox != null) await FlushOfflineAsync(ct).ConfigureAwait(false);
            return answer;
        }

        /// <summary>
        /// Replays the offline outbox in order; stops at the first transient failure. A permanent 4xx
        /// drops that entry. Returns how many entries are still waiting.
        /// </summary>
        public async Task<int> FlushOfflineAsync(CancellationToken ct = default)
        {
            var file = Outbox;
            if (file == null || !System.IO.File.Exists(file)) return 0;
            await outboxLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var lines = System.IO.File.ReadAllLines(file).Where(l => l.Trim().Length > 0).ToList();
                var left = new List<string>();
                for (var i = 0; i < lines.Count; i++)
                {
                    using var it = JsonDocument.Parse(lines[i]);
                    var r = it.RootElement;
                    try
                    {
                        await SendAsync(HttpMethod.Post, r.GetProperty("path").GetString()!, r.GetProperty("body").Clone(),
                            r.GetProperty("idem").GetString(), ct).ConfigureAwait(false);
                    }
                    catch (Exception e) when (Transient(e))
                    {
                        left = lines.Skip(i).ToList();
                        break;
                    }
                    catch (BivrothaException) { } // permanent 4xx: drop the entry
                }
                System.IO.File.WriteAllLines(file + ".tmp", left);
                if (System.IO.File.Exists(file)) System.IO.File.Delete(file);
                System.IO.File.Move(file + ".tmp", file);
                return left.Count;
            }
            finally { outboxLock.Release(); }
        }

        /// <summary>Fetches the flag document now (conditional on the last ETag).</summary>
        public async Task RefreshFlagsAsync(CancellationToken ct = default)
        {
            var cur = flags;
            using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl + Routes.Flags);
            await AuthorizeAsync(req, ct).ConfigureAwait(false);
            if (cur != null && cur.Etag.Length > 0) req.Headers.TryAddWithoutValidation("if-none-match", cur.Etag);
            using var res = await http.SendAsync(req, ct).ConfigureAwait(false);
            var raw = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
            if ((int)res.StatusCode == 304 && cur != null)
            {
                flags = new FlagCache { Flags = cur.Flags, Env = cur.Env, Etag = cur.Etag, At = DateTimeOffset.UtcNow };
                return;
            }
            if ((int)res.StatusCode >= 300) throw BivrothaException.From((int)res.StatusCode, raw);
            using var doc = JsonDocument.Parse(raw);
            var next = new FlagCache { Etag = res.Headers.ETag?.ToString() ?? "", At = DateTimeOffset.UtcNow };
            if (doc.RootElement.TryGetProperty("environment", out var env) && env.ValueKind == JsonValueKind.String)
                next.Env = env.GetString();
            if (doc.RootElement.TryGetProperty("flags", out var fs) && fs.ValueKind == JsonValueKind.Array)
                foreach (var f in fs.EnumerateArray())
                    if (f.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String) next.Flags[k.GetString()!] = f.Clone();
            flags = next;
        }

        /// <summary>
        /// Evaluates key locally for subject (the account id once known, so the variant is the same on
        /// every device). Without the personalization purpose or for an unknown flag: the fallback.
        /// One $exposure event is tracked per subject, flag and variant.
        /// </summary>
        public async Task<FlagDecision> FlagDecisionAsync(string key, string? subject, IEnumerable<string>? segments = null,
            IDictionary<string, object?>? traits = null, string fallback = "control", CancellationToken ct = default)
        {
            if (!Allowed("personalization")) return FlagDecision.Miss(fallback, "no_consent");
            var cur = flags;
            if (cur == null || DateTimeOffset.UtcNow - cur.At >= o.FlagsTtl)
            {
                try { await RefreshFlagsAsync(ct).ConfigureAwait(false); }
                catch (Exception) when (cur != null && !ct.IsCancellationRequested) { }
                catch (Exception) when (!ct.IsCancellationRequested) { return FlagDecision.Miss(fallback, "unknown_flag"); }
                cur = flags!;
            }
            if (!cur.Flags.TryGetValue(key, out var f)) return FlagDecision.Miss(fallback, "unknown_flag");
            var ctx = Flags.Parse(JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["subject"] = subject, ["personalization"] = true,
                ["segments"] = (segments ?? Enumerable.Empty<string>()).ToList(),
                ["traits"] = traits ?? new Dictionary<string, object?>(),
                ["environment"] = o.Environment ?? cur.Env,
                ["now"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            }));
            var d = Flags.Evaluate(f, ctx);
            if (d.Exposure && !string.IsNullOrEmpty(subject))
            {
                var epoch = f.ValueKind == JsonValueKind.Object && f.TryGetProperty("epoch", out var ep) && ep.ValueKind == JsonValueKind.Number
                    ? ep.GetInt64() : 0L;
                await ExposeAsync(key, d.Variant, subject!, epoch, ct).ConfigureAwait(false);
            }
            return d.WithReason(d.Exposure ? "evaluated" : "default");
        }

        /// <summary>The variant key; see <see cref="FlagDecisionAsync"/>.</summary>
        public async Task<string> FlagAsync(string key, string? subject, IEnumerable<string>? segments = null,
            IDictionary<string, object?>? traits = null, string fallback = "control", CancellationToken ct = default) =>
            (await FlagDecisionAsync(key, subject, segments, traits, fallback, ct).ConfigureAwait(false)).Variant;

        // AJ-83: the epoch is raised when an experiment on the flag starts or resumes; a new one sends again
        async Task ExposeAsync(string key, string variant, string subject, long epoch, CancellationToken ct)
        {
            var k = $"{key}\0{variant}\0{subject}\0{epoch}";
            lock (exposed)
            {
                if (!exposed.Add(k)) return;
                if (exposed.Count > 50_000) exposed.Clear(); // bounded; readouts dedupe repeats
            }
            try
            {
                await TrackAsync(new Event
                {
                    Name = "$exposure", Subject = new Subject { AnonymousId = subject },
                    Props = new Dictionary<string, object?> { ["flag"] = key, ["variant"] = variant },
                }, ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { } // an exposure must never break the caller
        }

        public async Task<JsonElement> FeaturesAsync(string subject, IEnumerable<string> patterns, string purpose, CancellationToken ct = default)
        {
            var q = $"keys={Uri.EscapeDataString(string.Join(",", patterns))}&purpose={Uri.EscapeDataString(purpose)}";
            return await SendAsync(HttpMethod.Get, SubjectPath(Routes.ProfileFeatures, subject) + "?" + q,
                null, null, ct).ConfigureAwait(false);
        }

        static string SubjectPath(string route, string subject) =>
            route.Replace("{subject}", Uri.EscapeDataString(subject));

        static string Query(params (string Key, string? Value)[] kv) => string.Join("&",
            kv.Where(p => p.Value != null)
                .Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value!)));

        /// <summary>
        /// The profile document (PRO-1); an unknown subject is {"known": false}, not an error.
        /// include and keys narrow it; explain adds why each value is there (PRO-4).
        /// </summary>
        public async Task<JsonElement> ProfileAsync(string subject,
            string purpose = "personalization", IEnumerable<string>? include = null,
            IEnumerable<string>? keys = null, bool explain = false, CancellationToken ct = default)
        {
            var inc = include == null ? null : string.Join(",", include);
            var ks = keys == null ? null : string.Join(",", keys);
            var q = Query(("purpose", purpose), ("include", inc == "" ? null : inc),
                ("keys", ks == "" ? null : ks), ("explain", explain ? "1" : null));
            try
            {
                return await SendAsync(HttpMethod.Get, SubjectPath(Routes.Profile, subject) + "?" + q,
                    null, null, ct).ConfigureAwait(false);
            }
            catch (BivrothaException e) when (e.Status == 404)
            {
                using var doc = JsonDocument.Parse("{\"known\":false}");
                return doc.RootElement.Clone();
            }
        }

        public Task<JsonElement> GetPreferencesAsync(string subject,
            CancellationToken ct = default) =>
            SendAsync(HttpMethod.Get, SubjectPath(Routes.ProfilePreferences, subject), null, null, ct);

        /// <summary>Stated preferences (PREF-1); a null value clears that key. Needs
        /// personalization; false without a call when it is not granted.</summary>
        public async Task<bool> SetPreferencesAsync(string subject,
            IDictionary<string, object?> values, CancellationToken ct = default)
        {
            if (!Allowed("personalization")) return false;
            await SendAsync(HttpMethod.Put, SubjectPath(Routes.ProfilePreferences, subject),
                new Dictionary<string, object?> { ["values"] = values }, NewUuidV7(), ct)
                .ConfigureAwait(false);
            return true;
        }

        /// <summary>Sets the <c>sizes</c> preference: the person's sizes per garment domain and sizing system.</summary>
        public Task<bool> SetSizesAsync(IEnumerable<SizeEntry> sizes, string subject,
            CancellationToken ct = default) =>
            SetPreferencesAsync(subject,
                new Dictionary<string, object?> { ["sizes"] = sizes.Select(s => (object?)s.ToWire()).ToList() }, ct);

        public Task<JsonElement> ClearPreferencesAsync(string subject,
            CancellationToken ct = default) =>
            SendAsync(HttpMethod.Delete, SubjectPath(Routes.ProfilePreferences, subject), null, null, ct);

        /// <summary>
        /// Joins an anonymous id to an account at login (ID-2) and says what happened: profileId,
        /// merged, accountWasKnown, eventsMoved. null without personalization consent (nothing sent); a shared-device clash
        /// throws BivrothaException 409 identity_conflict.
        /// </summary>
        public async Task<JsonElement?> AliasAsync(string anonymousId, string accountId,
            string? purpose = null, CancellationToken ct = default)
        {
            if (!Allowed(string.IsNullOrEmpty(purpose) ? "personalization" : purpose)) return null;
            var body = new Dictionary<string, object?>
            {
                ["anonymousId"] = anonymousId,
                ["accountId"] = accountId,
            };
            return await SendAsync(HttpMethod.Post, Routes.Alias, body, null, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Joins many anonymous ids to accounts (POST /v1/alias/batch), 1000 pairs per request: longer lists are
        /// sent in chunks and the answers joined, Index counting over the whole list. Each pair is answered on its
        /// own, so a conflict in one never fails the others. Load the aliases first, then import the history, so
        /// imported events land on the account profiles. With <paramref name="dryRun"/> nothing is changed and each
        /// row says what would happen. Needs personalization consent like <see cref="AliasAsync"/>: null without it,
        /// nothing sent.
        /// </summary>
        public async Task<AliasBatchResult?> AliasBatchAsync(IEnumerable<AliasPair> pairs, bool dryRun = false,
            string? purpose = null, CancellationToken ct = default)
        {
            if (!Allowed(string.IsNullOrEmpty(purpose) ? "personalization" : purpose)) return null;
            var list = pairs.ToList();
            var outcome = new AliasBatchResult { DryRun = dryRun };
            for (var i = 0; i < list.Count; i += 1000)
            {
                var body = new Dictionary<string, object?>
                {
                    ["pairs"] = list.Skip(i).Take(1000).Select(p =>
                    {
                        var w = new Dictionary<string, object?> { ["anonymousId"] = p.AnonymousId, ["accountId"] = p.AccountId };
                        if (p.ObservedAt != null) w["observedAt"] = p.ObservedAt;
                        return w;
                    }).ToList(),
                };
                if (dryRun) body["dryRun"] = true;
                var r = await SendAsync(HttpMethod.Post, Routes.AliasBatch, body, null, ct).ConfigureAwait(false);
                if (r.ValueKind == JsonValueKind.Object && r.TryGetProperty("results", out var rows) && rows.ValueKind == JsonValueKind.Array)
                    outcome.Results.AddRange(rows.EnumerateArray().Select(x => AliasBatchRow.From(x, i)));
                if (r.ValueKind == JsonValueKind.Object && r.TryGetProperty("counts", out var counts) && counts.ValueKind == JsonValueKind.Object)
                    foreach (var k in outcome.Counts.Keys.ToList()) outcome.Counts[k] += J.Int(counts, k);
            }
            return outcome;
        }

        /// <summary>Did it arrive: {"event": {"id", "status", "reason", ...}}.</summary>
        public Task<JsonElement> EventFateAsync(string eventId, CancellationToken ct = default) =>
            SendAsync(HttpMethod.Get, Routes.EventFate.Replace("{id}", Uri.EscapeDataString(eventId)),
                null, null, ct);

        /// <summary>Newest events of the property in any lane, by status and subject
        /// (P0-3).</summary>
        public Task<JsonElement> RecentEventsAsync(string? status = null, string? subject = null,
            int? limit = null, CancellationToken ct = default)
        {
            var q = Query(("status", status), ("subject", subject), ("limit", limit?.ToString()));
            return SendAsync(HttpMethod.Get, q.Length == 0 ? Routes.Events : Routes.Events + "?" + q,
                null, null, ct);
        }

        /// <summary>Profile changes after <paramref name="after"/> (PRO-10): {changes, next}.
        /// names "legacy" returns segment_* kinds.</summary>
        public Task<JsonElement> ChangesAsync(string? after = null, string? subject = null,
            int? limit = null, string? names = null, CancellationToken ct = default) =>
            SendAsync(HttpMethod.Get, Routes.ProfileChanges + "?" + Query(("after", after),
                ("subject", subject), ("limit", limit?.ToString()), ("names", names)),
                null, null, ct);

        /// <summary>
        /// Follows the SSE change stream, calling onChange per change, reconnecting from the last
        /// id with jittered backoff until ct is cancelled. A 4xx other than 429 throws.
        /// </summary>
        public async Task ChangeStreamAsync(Action<JsonElement> onChange, string? after = null,
            string? subject = null, string? names = null, CancellationToken ct = default)
        {
            var backoff = 1000.0;
            while (!ct.IsCancellationRequested)
            {
                var q = Query(("after", after), ("subject", subject), ("names", names));
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get,
                        baseUrl + Routes.ProfileChangesStream + "?" + q);
                    await AuthorizeAsync(req, ct).ConfigureAwait(false);
                    req.Headers.TryAddWithoutValidation("accept", "text/event-stream");
                    using var res = await http
                        .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                        .ConfigureAwait(false);
                    var code = (int)res.StatusCode;
                    if (code >= 400 && code < 500 && code != 429)
                        throw BivrothaException.From(code,
                            await res.Content.ReadAsStringAsync().ConfigureAwait(false));
                    if (code == 200)
                    {
                        using var stream =
                            await res.Content.ReadAsStreamAsync().ConfigureAwait(false);
                        using var reader = new System.IO.StreamReader(stream, Encoding.UTF8);
                        var parser = new Sse();
                        var cb = new char[8192];
                        int n;
                        while (!ct.IsCancellationRequested
                            && (n = await reader.ReadAsync(cb, 0, cb.Length)
                                .ConfigureAwait(false)) > 0)
                        {
                            foreach (var ev in parser.Feed(new string(cb, 0, n)))
                            {
                                if (ev.Event != "change") continue;
                                using var doc = JsonDocument.Parse(ev.Data);
                                var ch = doc.RootElement.Clone();
                                after = ev.Id.Length > 0 ? ev.Id
                                    : ch.TryGetProperty("id", out var cid) ? cid.ToString() : after;
                                backoff = 1000;
                                onChange(ch);
                            }
                        }
                    }
                }
                catch (BivrothaException) { throw; }
                catch (Exception) when (!ct.IsCancellationRequested) { } // reconnect below
                if (ct.IsCancellationRequested) return;
                var r = rng ??= new Random(Guid.NewGuid().GetHashCode());
                var wait = TimeSpan.FromMilliseconds(backoff / 2 + r.NextDouble() * backoff);
                try { await (o.Sleep ?? Task.Delay)(wait, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                backoff = Math.Min(backoff * 2, 30000);
            }
        }

        /// <summary>Who or what set each preference value (stated, inferred or network),
        /// newest first.</summary>
        public async Task<JsonElement> PreferenceHistoryAsync(
            string subject, int limit = 100, CancellationToken ct = default)
        {
            var path = SubjectPath(Routes.PreferenceHistory, subject) + $"?limit={limit}";
            return await SendAsync(HttpMethod.Get, path, null, null, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Mints a visitor token (PRO-6) for the anonymous visitor this server served; the
        /// browser sends it as X-Bivrotha-Visitor to read or change only that visitor's
        /// profile. Returns token, header, subject and expiresAt. ttlSeconds: 60 to 2592000,
        /// or 0 for 24h.
        /// </summary>
        public Task<JsonElement> VisitorTokenAsync(string subject, int ttlSeconds = 0,
            CancellationToken ct = default)
        {
            var body = new Dictionary<string, object?> { ["subject"] = subject };
            if (ttlSeconds > 0) body["ttlSeconds"] = ttlSeconds;
            return SendAsync(HttpMethod.Post, Routes.VisitorTokens, body, null, ct);
        }

        /// <summary>
        /// Account or group profile (PRO-12). <paramref name="update"/> carries kind, traits,
        /// members, addMembers, removeMembers (members: { subject, role }). Traits merge;
        /// members replaces.
        /// </summary>
        public Task<JsonElement> SetGroupAsync(string groupId, object update,
            CancellationToken ct = default) =>
            SendAsync(HttpMethod.Put, Routes.Group.Replace("{group}", Uri.EscapeDataString(groupId)),
                update, null, ct);

        /// <summary>The group rolled up from its members' consent-gated documents.</summary>
        public Task<JsonElement> GetGroupAsync(string groupId, string? purpose = null,
            string? after = null, int? limit = null, CancellationToken ct = default)
        {
            var q = new List<string>();
            if (purpose != null) q.Add($"purpose={Uri.EscapeDataString(purpose)}");
            if (after != null) q.Add($"after={Uri.EscapeDataString(after)}");
            if (limit != null) q.Add($"limit={limit}");
            var path = Routes.Group.Replace("{group}", Uri.EscapeDataString(groupId))
                + (q.Count > 0 ? "?" + string.Join("&", q) : "");
            return SendAsync(HttpMethod.Get, path, null, null, ct);
        }

        /// <summary>
        /// The one recommend body (docs/recommendations.md). <paramref name="extra"/> carries the other fields
        /// as-is: strategy, itemId, segmentId, candidateIds, candidates, seenIds, filters, rules, fields.
        /// candidates: [{id, brand, size, category, price (number or {amount, currency})}]; the response's
        /// "removed" lists {id, reason} for candidates left out.
        /// </summary>
        public Task<JsonElement> RecommendAsync(string? slot = null, string? catalog = null, string? subject = null,
            int limit = 0, string? purpose = null, IDictionary<string, object?>? extra = null,
            CancellationToken ct = default) =>
            SendAsync(HttpMethod.Post, Routes.Recommend,
                RecommendBody(slot, catalog, subject, limit, purpose, extra), null, ct);

        /// <summary>
        /// What visitors like this one went on to do (POST /v1/lookalike, docs/lookalikes.md): aggregates
        /// over at least 50 similar past visitors, never ids. <paramref name="context"/> is the first request
        /// and session (referrer, utm, userAgent, landingUrl, localHour, events); <paramref name="options"/>
        /// may hold subject, consent, scope, outcomes and explain. Nulls are dropped; nothing is attached.
        /// </summary>
        public Task<JsonElement> LookalikeAsync(IDictionary<string, object?>? context = null,
            IDictionary<string, object?>? options = null, CancellationToken ct = default)
        {
            var body = LookalikeBody(options);
            if (context != null) body["context"] = context;
            return SendAsync(HttpMethod.Post, Routes.Lookalike, body, null, ct);
        }

        /// <summary>Similarity to a seed (segment, audience, list, best_customers); options: subject or context.</summary>
        public Task<JsonElement> LookalikeScoreAsync(string seed, IDictionary<string, object?>? options = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(seed)) throw new ArgumentException("seed is required", nameof(seed));
            var body = new Dictionary<string, object?> { ["seed"] = seed };
            foreach (var kv in LookalikeBody(options)) body[kv.Key] = kv.Value;
            return SendAsync(HttpMethod.Post, Routes.LookalikeScore, body, null, ct);
        }

        static Dictionary<string, object?> LookalikeBody(IDictionary<string, object?>? options)
        {
            var body = new Dictionary<string, object?>();
            if (options != null)
                foreach (var kv in options)
                    if (kv.Value != null) body[kv.Key] = kv.Value;
            return body;
        }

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

        // Proto-JSON event.v1.Envelope. The subject carries the anonymous id and/or the account id; with neither it is empty.
        static Dictionary<string, object?> Envelope(string id, string name, IDictionary<string, object?>? props, Subject? who, string? purpose, List<object>? ids, string? traceparent = null, string? occurredAt = null)
        {
            purpose = string.IsNullOrEmpty(purpose) ? DefaultPurpose : purpose!;
            if (Purposes.TryGetValue(purpose, out var p)) purpose = p;
            var subject = new Dictionary<string, object?>();
            // The anonymous id only when there is one: with an account id alone the edge stores the event
            // under the account, and an event id must never stand in for a subject.
            if (!string.IsNullOrEmpty(who?.AnonymousId)) subject["propertyIdScoped"] = who!.AnonymousId;
            if (!string.IsNullOrEmpty(who?.AccountId)) subject["accountId"] = who!.AccountId;
            if (ids != null && ids.Count > 0) subject["identifiers"] = ids;
            var env = new Dictionary<string, object?>
            {
                ["eventId"] = id, ["eventName"] = name, ["schemaVersion"] = 1,
                ["occurredAt"] = occurredAt ?? DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
                ["subject"] = subject, ["purposes"] = new[] { purpose },
                ["provenance"] = new Dictionary<string, object?> { ["sdk"] = Sdk, ["sdkVersion"] = SdkVersion },
            };
            env["attributes"] = props ?? new Dictionary<string, object?>(); // always an object, like the other SDKs (EV-14 conformance)
            if (traceparent != null) env["traceparent"] = traceparent;
            return env;
        }

        // Management API (EV-10, REC-3): the host the token URL points at, like the py SDK.
        string Mgmt(string path, IDictionary<string, string?>? q = null)
        {
            var i = o.TokenUrl.IndexOf("/api/oauth/token", StringComparison.Ordinal);
            var url = (i >= 0 ? o.TokenUrl.Substring(0, i) : o.TokenUrl).TrimEnd('/') + "/api/v1" + path;
            var own = q != null && q.ContainsKey("orgId"); // a call that names its own orgId wins
            // Environment selects the data space (prod is the default and is not sent); a per-call value wins.
            var env = (q != null && q.ContainsKey("environment")) || o.Environment == "prod" ? null : o.Environment;
            var all = new[] { new KeyValuePair<string, string?>("orgId", own ? null : o.Org), new KeyValuePair<string, string?>("environment", env) }
                .Concat(q ?? new Dictionary<string, string?>()); // orgId first, like the py SDK
            var qs = string.Join("&", all.Where(kv => !string.IsNullOrEmpty(kv.Value))
                .Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value!)));
            return qs.Length == 0 ? url : url + "?" + qs;
        }

        /// <summary>
        /// Every item of a management list (GET <paramref name="path"/>, e.g. "/audiences"), fetched page by
        /// page as you enumerate. <paramref name="query"/> (sort, limit, search, filter[f]) is copied, never
        /// changed; the cursor follows nextCursor until it is null. Items come from items|rows|members|nodes.
        /// </summary>
        public async IAsyncEnumerable<JsonElement> PaginateAsync(string path, IDictionary<string, string?>? query = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            var q = query == null ? new Dictionary<string, string?>() : new Dictionary<string, string?>(query);
            while (true)
            {
                var page = await SendAsync(HttpMethod.Get, Mgmt(path, q), null, null, ct).ConfigureAwait(false);
                if (page.ValueKind != JsonValueKind.Object) yield break;
                foreach (var k in new[] { "items", "rows", "members", "nodes", "profiles" })
                    if (page.TryGetProperty(k, out var items) && items.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var it in items.EnumerateArray()) yield return it;
                        break;
                    }
                // profile export answers `next`
                if (!(page.TryGetProperty("nextCursor", out var next) || page.TryGetProperty("next", out next)) || next.ValueKind != JsonValueKind.String ||
                    string.IsNullOrEmpty(next.GetString())) yield break;
                q["cursor"] = next.GetString();
            }
        }

        /// <summary>Management jobs: every long-running operation of the API reports its status here.</summary>
        public JobsApi Jobs => jobs ??= new JobsApi(this);
        JobsApi? jobs;

        public sealed class JobsApi
        {
            readonly BivrothaClient c;
            internal JobsApi(BivrothaClient c) { this.c = c; }

            /// <summary>One page, newest first: {items, total, nextCursor}. Query keys: kind, status, limit, cursor.</summary>
            public Task<JsonElement> ListAsync(IDictionary<string, string?>? query = null, CancellationToken ct = default) =>
                c.SendAsync(HttpMethod.Get, c.Mgmt("/jobs", query), null, null, ct);

            public Task<JsonElement> GetAsync(string id, CancellationToken ct = default) =>
                c.SendAsync(HttpMethod.Get, c.Mgmt("/jobs/" + Uri.EscapeDataString(id)), null, null, ct);

            /// <summary>Cancels a queued or running job; 409 conflict when it has already ended.</summary>
            public Task<JsonElement> CancelAsync(string id, CancellationToken ct = default) =>
                c.SendAsync(HttpMethod.Post, c.Mgmt("/jobs/" + Uri.EscapeDataString(id) + "/cancel"), null, null, ct);

            /// <summary>
            /// Polls until the job has ended and returns it (succeeded, failed or cancelled: check status).
            /// Throws code job_wait_timeout (status 0) after timeout (default 5 minutes); the job keeps running.
            /// </summary>
            public async Task<JsonElement> WaitAsync(string id, TimeSpan? timeout = null, TimeSpan? interval = null,
                CancellationToken ct = default)
            {
                var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromMinutes(5));
                var every = interval ?? TimeSpan.FromSeconds(2);
                while (true)
                {
                    var job = await GetAsync(id, ct).ConfigureAwait(false);
                    var st = job.ValueKind == JsonValueKind.Object && job.TryGetProperty("status", out var v) ? v.GetString() : null;
                    if (st != "queued" && st != "running") return job;
                    var left = until - DateTime.UtcNow;
                    if (left <= TimeSpan.Zero)
                        throw BivrothaException.Coded(0, "job_wait_timeout", $"job {id} is still {st}");
                    await Task.Delay(every < left ? every : left, ct).ConfigureAwait(false);
                }
            }
        }

        /// <summary>GET /consent/tombstones: whether the subject is erased, and whether the tombstone is still active.</summary>
        public Task<JsonElement> GetTombstoneAsync(string subject, CancellationToken ct = default) =>
            SendAsync(HttpMethod.Get, Mgmt("/consent/tombstones", new Dictionary<string, string?> { ["subject"] = subject }), null, null, ct);

        /// <summary>DELETE /consent/tombstones: lifts the tombstone, with the reason kept in the audit trail.</summary>
        public Task<JsonElement> LiftTombstoneAsync(string subject, string reason, CancellationToken ct = default) =>
            SendAsync(HttpMethod.Delete, Mgmt("/consent/tombstones", new Dictionary<string, string?> { ["subject"] = subject }),
                new Dictionary<string, object?> { ["reason"] = reason }, null, ct);

        /// <summary>The aspect catalogue: the standard vocabulary plus your org's overrides.</summary>
        public AspectsApi Aspects => aspects ??= new AspectsApi(this);
        AspectsApi? aspects;

        public sealed class AspectsApi
        {
            readonly BivrothaClient c;
            internal AspectsApi(BivrothaClient c) { this.c = c; }

            /// <summary>One page: {items, total, nextCursor}. Query keys: search, domain, sensitivity, cursor, limit.</summary>
            public Task<JsonElement> ListAsync(IDictionary<string, string?>? query = null, CancellationToken ct = default) =>
                c.SendAsync(HttpMethod.Get, c.Mgmt("/aspects", query), null, null, ct);

            /// <summary>Every aspect matching the query, paged lazily.</summary>
            public IAsyncEnumerable<JsonElement> AllAsync(IDictionary<string, string?>? query = null, CancellationToken ct = default) =>
                c.PaginateAsync("/aspects", query, ct);

            /// <summary>One aspect with relations and graph; depth 1 or 2.</summary>
            public Task<JsonElement> GetAsync(string key, int? depth = null, CancellationToken ct = default) =>
                c.SendAsync(HttpMethod.Get, c.Mgmt("/aspects/" + Uri.EscapeDataString(key),
                    depth == null ? null : new Dictionary<string, string?> { ["depth"] = depth.ToString() }), null, null, ct);

            /// <summary>
            /// <see cref="GetAsync(string, int?, CancellationToken)"/> narrowed to relation kinds
            /// (<paramref name="types"/>, comma-separated) and edge weight.
            /// </summary>
            public Task<JsonElement> GetAsync(string key, int? depth, string? types, double? minWeight, CancellationToken ct = default) =>
                c.SendAsync(HttpMethod.Get, c.Mgmt("/aspects/" + Uri.EscapeDataString(key), new Dictionary<string, string?>
                {
                    ["depth"] = depth?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["types"] = types,
                    ["minWeight"] = minWeight?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                }), null, null, ct);

            public Task<JsonElement> DomainsAsync(CancellationToken ct = default) =>
                c.SendAsync(HttpMethod.Get, c.Mgmt("/aspects/domains"), null, null, ct);

            /// <summary>{disabled?, label?, purposes?, explicitConsent?}; a null value resets that field.</summary>
            public Task<JsonElement> SetOverrideAsync(string key, object @override, CancellationToken ct = default) =>
                c.SendAsync(HttpMethod.Put, c.Mgmt("/aspects/" + Uri.EscapeDataString(key) + "/override"), @override, null, ct);

            public Task ClearOverrideAsync(string key, CancellationToken ct = default) =>
                c.SendAsync(HttpMethod.Delete, c.Mgmt("/aspects/" + Uri.EscapeDataString(key) + "/override"), null, null, ct);
        }

        /// <summary>GET /billing: plan, period, usage and devLookups {used, limit}.</summary>
        public Task<JsonElement> BillingAsync(CancellationToken ct = default) =>
            SendAsync(HttpMethod.Get, Mgmt("/billing"), null, null, ct);

        /// <summary>POST /schemas/vocabulary: {vocabulary, events:[{eventName, status, error?}]}; merge adds missing optional fields.</summary>
        public Task<JsonElement> InstallVocabularyAsync(string version = "v1", bool merge = false, CancellationToken ct = default) =>
            SendAsync(HttpMethod.Post, Mgmt("/schemas/vocabulary", new Dictionary<string, string?>
            {
                ["version"] = string.IsNullOrEmpty(version) ? "v1" : version,
                ["merge"] = merge ? "true" : null,
            }), null, null, ct);

        /// <summary>DELETE /events by subject, event id or time range; dryRun counts without deleting.</summary>
        public Task<JsonElement> DeleteEventsAsync(string? subject = null, string? eventId = null, string? from = null,
            string? to = null, string? eventName = null, bool dryRun = false, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(subject) && string.IsNullOrEmpty(eventId) && string.IsNullOrEmpty(from) && string.IsNullOrEmpty(to))
                throw new ArgumentException("subject, eventId or a time range required");
            var q = new Dictionary<string, string?>
            {
                ["subject"] = subject, ["eventId"] = eventId, ["from"] = from, ["to"] = to,
                ["eventName"] = eventName, ["propertyId"] = o.PropertyId, ["dryRun"] = dryRun ? "true" : null,
            };
            return SendAsync(HttpMethod.Delete, Mgmt("/events", q), null, NewUuidV7(), ct);
        }

        /// <summary>POST /events/refunds: full refund when amount (a decimal string) is null.</summary>
        public Task<JsonElement> RefundAsync(string eventId, string reason, string? amount = null, string? currency = null,
            CancellationToken ct = default)
        {
            var body = new Dictionary<string, object?> { ["eventId"] = eventId, ["reason"] = reason };
            if (amount != null) body["amount"] = amount;
            if (currency != null) body["currency"] = currency;
            return SendAsync(HttpMethod.Post, Mgmt("/events/refunds"), body, NewUuidV7(), ct);
        }

        /// <summary>GET /events/refunds, optionally for one purchase.</summary>
        public Task<JsonElement> RefundsAsync(string? eventId = null, CancellationToken ct = default) =>
            SendAsync(HttpMethod.Get, Mgmt("/events/refunds", new Dictionary<string, string?> { ["eventId"] = eventId }), null, null, ct);

        /// <summary>
        /// PUT /catalogs/items in chunks of 1000. mode "replace" over more than one chunk uses a replace
        /// session: nothing is deleted until commit; a failed chunk aborts it. Returns upserted and deleted.
        /// effects "profile_only" or "none" (MK-44) stores the items without letting their changes start journeys
        /// (a history load); "all" or null sends nothing.
        /// </summary>
        public async Task<(long Upserted, long? Deleted)> CatalogUpsertAsync(IReadOnlyList<object> items,
            string catalog = "default", string mode = "upsert", CancellationToken ct = default, string? effects = null)
        {
            if (items.Count == 0) return (0, null);
            var url = Mgmt("/catalogs/items");
            string? rid = null;
            if (mode == "replace" && items.Count > 1000)
                rid = (await SendAsync(HttpMethod.Post, Mgmt("/catalogs/items/replace"), new Dictionary<string, object?> { ["catalog"] = catalog },
                    NewUuidV7(), ct).ConfigureAwait(false)).GetProperty("replaceId").GetString();
            long upserted = 0;
            long? deleted = null;
            try
            {
                for (var i = 0; i < items.Count; i += 1000)
                {
                    var body = new Dictionary<string, object?>
                    {
                        ["catalog"] = catalog, ["mode"] = mode, ["items"] = items.Skip(i).Take(1000).ToList(),
                    };
                    if (rid != null) body["replaceId"] = rid;
                    if (effects is "profile_only" or "none") body["effects"] = effects;
                    var r = await SendAsync(HttpMethod.Put, url, body, NewUuidV7(), ct).ConfigureAwait(false);
                    if (r.ValueKind == JsonValueKind.Object)
                    {
                        if (r.TryGetProperty("upserted", out var u)) upserted += u.GetInt64();
                        if (r.TryGetProperty("deleted", out var d)) deleted = d.GetInt64();
                    }
                }
                if (rid != null)
                    deleted = (await SendAsync(HttpMethod.Post, Mgmt("/catalogs/items/replace/commit"),
                        new Dictionary<string, object?> { ["catalog"] = catalog, ["replaceId"] = rid }, NewUuidV7(), ct)
                        .ConfigureAwait(false)).GetProperty("deleted").GetInt64();
            }
            catch
            {
                if (rid != null)
                    try { await SendAsync(HttpMethod.Delete, Mgmt("/catalogs/items/replace", new Dictionary<string, string?> { ["replaceId"] = rid }), null, null, ct).ConfigureAwait(false); }
                    catch { /* the session expires on its own and deletes nothing */ }
                throw;
            }
            return (upserted, deleted);
        }

        /// <summary>POST /catalogs/items/import (RC-27): queues an import of the file at <paramref name="url"/>; the
        /// <paramref name="options"/> (catalog, format, compression, mode, replaceId, maxRejects, effects) are posted as given.</summary>
        public Task<JsonElement> CatalogImportAsync(string url, IDictionary<string, object?>? options = null, CancellationToken ct = default)
        {
            var body = new Dictionary<string, object?> { ["url"] = url };
            foreach (var kv in options ?? new Dictionary<string, object?>()) body[kv.Key] = kv.Value;
            return SendAsync(HttpMethod.Post, Mgmt("/catalogs/items/import"), body, NewUuidV7(), ct);
        }

        /// <summary>DELETE /catalogs/items by ids, in chunks of 1000. reason "sold" (MK-44) logs each delete as a sale,
        /// which starts the journeys whose entry is a sold change; the default "removed" starts none. Returns the count deleted.</summary>
        public async Task<long> CatalogDeleteAsync(IReadOnlyList<string> ids, string catalog = "default", string? reason = null, CancellationToken ct = default)
        {
            long deleted = 0;
            for (var i = 0; i < ids.Count; i += 1000)
            {
                var body = new Dictionary<string, object?> { ["catalog"] = catalog, ["ids"] = ids.Skip(i).Take(1000).ToList() };
                if (reason == "sold") body["reason"] = "sold";
                var r = await SendAsync(HttpMethod.Delete, Mgmt("/catalogs/items"), body, NewUuidV7(), ct).ConfigureAwait(false);
                if (r.ValueKind == JsonValueKind.Object && r.TryGetProperty("deleted", out var d)) deleted += d.GetInt64();
            }
            return deleted;
        }

        /// <summary>GET /catalogs/changes (MK-44): what the catalog log detected (created, price_dropped, back_in_stock,
        /// sold, ...), oldest first. Page with <paramref name="after"/> (the last changeId read); nextAfter is set while
        /// more follow. Only the options given are sent; the answer is returned as it came.</summary>
        public Task<JsonElement> CatalogChangesAsync(string? catalog = null, string? kind = null, long? after = null, int? limit = null, CancellationToken ct = default) =>
            SendAsync(HttpMethod.Get, Mgmt("/catalogs/changes", new Dictionary<string, string?>
            {
                ["catalog"] = catalog, ["kind"] = kind, ["after"] = after?.ToString(), ["limit"] = limit?.ToString(),
            }), null, null, ct);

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
                using var res = await http.PostAsync(o.TokenUrl, form, ct).ConfigureAwait(false);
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
                int? retryAfter;
                try
                {
                    (status, raw, retryAfter) = await OnceAsync(method, path, payload, idem, ct).ConfigureAwait(false);
                }
                catch (Exception) when (!last && !ct.IsCancellationRequested) { await Backoff(attempt, ct).ConfigureAwait(false); continue; }
                if (status < 300)
                {
                    if (raw.Length == 0 || status == 204) return default;
                    using var doc = JsonDocument.Parse(raw);
                    return doc.RootElement.Clone();
                }
                var err = BivrothaException.From(status, raw, retryAfter);
                // erase_rate_limited is not retryable: its Retry-After can be most of an hour
                if (!err.Retryable || last) throw err;
                await Backoff(attempt, ct, err.RetryAfter).ConfigureAwait(false);
            }
        }

        Task Backoff(int attempt, CancellationToken ct, int retryAfterSeconds = 0)
        {
            var r = rng ??= new Random(Guid.NewGuid().GetHashCode());
            var ms = Math.Max(retryAfterSeconds * 1000.0, r.NextDouble() * Math.Min(5000, 100 * Math.Pow(2, attempt)));
            return (o.Sleep ?? Task.Delay)(TimeSpan.FromMilliseconds(ms), ct);
        }

        async Task AuthorizeAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (!string.IsNullOrEmpty(o.PropertyId))
            {
                req.Headers.TryAddWithoutValidation("x-bivrotha-property", o.PropertyId);
                req.Headers.TryAddWithoutValidation("x-bivrotha-secret", o.ApiKey);
            }
            else req.Headers.TryAddWithoutValidation("authorization", "Bearer " + await TokenAsync(ct).ConfigureAwait(false));
        }

        async Task<(int, string, int?)> OnceAsync(HttpMethod method, string path, string? payload, string? idem, CancellationToken ct)
        {
            using var req = new HttpRequestMessage(method, path.StartsWith("http://") || path.StartsWith("https://") ? path : baseUrl + path);
            await AuthorizeAsync(req, ct).ConfigureAwait(false);
            if (payload != null) req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            if (idem != null) req.Headers.TryAddWithoutValidation("idempotency-key", idem);
            using var res = await http.SendAsync(req, ct).ConfigureAwait(false);
            var wait = res.Headers.RetryAfter?.Delta;
            return ((int)res.StatusCode, await res.Content.ReadAsStringAsync().ConfigureAwait(false),
                wait.HasValue ? (int?)(int)wait.Value.TotalSeconds : null);
        }
    }
}
