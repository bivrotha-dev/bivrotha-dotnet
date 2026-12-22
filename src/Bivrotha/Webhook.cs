using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace Bivrotha
{
    /// <summary>
    /// Webhook signatures. Every Bivrotha webhook, and every signed envelope, carries
    /// <c>X-Bivrotha-Signature: t=&lt;unix&gt;,v1=&lt;hex hmac-sha256 of "&lt;t&gt;.&lt;body&gt;"&gt;</c>.
    /// Verify against the raw body, before any JSON parsing.
    /// </summary>
    public static class Webhook
    {
        public const string SignatureHeader = "X-Bivrotha-Signature";
        public const string EventHeader = "X-Bivrotha-Event";
        public const string DeliveryHeader = "X-Bivrotha-Delivery";
        /// <summary>The largest clock difference <see cref="Verify"/> accepts.</summary>
        public static readonly TimeSpan DefaultTolerance = TimeSpan.FromMinutes(5);

        static string Mac(string secret, string msg)
        {
            using var h = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
            var sb = new StringBuilder(64);
            foreach (var b in h.ComputeHash(Encoding.UTF8.GetBytes(msg))) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        /// <summary>The signature header value for <paramref name="body"/> at unix time <paramref name="unixSeconds"/>.</summary>
        public static string Sign(string secret, string body, long unixSeconds) =>
            "t=" + unixSeconds + ",v1=" + Mac(secret, unixSeconds + "." + body);

        /// <summary>
        /// True when <paramref name="header"/> signs <paramref name="body"/> and its timestamp is within
        /// <paramref name="tolerance"/> of <paramref name="now"/> (default: <see cref="DefaultTolerance"/>, the clock).
        /// Any v1 may match: while a secret is rotated the header carries one v1 per secret.
        /// </summary>
        public static bool Verify(string secret, string body, string? header, TimeSpan? tolerance = null, DateTimeOffset? now = null)
        {
            var tol = tolerance is { } t && t > TimeSpan.Zero ? t : DefaultTolerance;
            string? ts = null;
            var v1s = new List<string>();
            foreach (var part in (header ?? "").Split(','))
            {
                var p = part.Trim();
                var eq = p.IndexOf('=');
                if (eq < 0) continue;
                var k = p.Substring(0, eq);
                var v = p.Substring(eq + 1);
                if (k == "t") ts = v;
                else if (k == "v1" && v.Length > 0) v1s.Add(v);
            }
            if (ts == null || !long.TryParse(ts, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var unix) || v1s.Count == 0)
                return false;
            var diff = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds() - unix;
            if (Math.Abs(diff) > tol.TotalSeconds) return false;
            var want = Mac(secret, ts + "." + body);
            var ok = false;
            foreach (var v in v1s) ok |= FixedTimeEquals(v, want);
            return ok;
        }

        // netstandard2.0 has no CryptographicOperations; a length difference is not secret.
        static bool FixedTimeEquals(string a, string b)
        {
            if (a.Length != b.Length) return false;
            var d = 0;
            for (var i = 0; i < a.Length; i++) d |= a[i] ^ b[i];
            return d == 0;
        }
    

        /// <summary>
        /// Verifies a webhook against its raw <paramref name="body"/> and returns the typed event. Pass the request
        /// <paramref name="headers"/>, or <paramref name="signature"/> alone with <paramref name="eventName"/> naming the type.
        /// Throws <see cref="BivrothaException"/> with code <c>webhook_signature_invalid</c> (401: bad or missing signature, or a
        /// timestamp outside the tolerance) or <c>webhook_payload_invalid</c> (400: the body is not JSON). The legacy
        /// <c>sha256=&lt;hmac of body&gt;</c> of status subscriptions is accepted. A type this SDK version does not know comes back
        /// with a null family, so a type added later never breaks a receiver; with <paramref name="strict"/> it throws
        /// <c>webhook_unknown_type</c> instead.
        /// </summary>
        public static WebhookEvent ConstructEvent(string secret, string body, IReadOnlyDictionary<string, string>? headers = null,
            string? signature = null, string? eventName = null, string? deliveryId = null, bool strict = false,
            TimeSpan? tolerance = null, DateTimeOffset? now = null)
        {
            string? Header(string name)
            {
                if (headers != null)
                    foreach (var kv in headers)
                        if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(kv.Value)) return kv.Value;
                return null;
            }
            var sig = signature ?? Header(SignatureHeader);
            var ok = sig != null && sig.StartsWith("sha256=", StringComparison.Ordinal)
                ? FixedTimeEquals(sig.Substring(7), Mac(secret, body))
                : Verify(secret, body, sig, tolerance, now);
            if (!ok) throw Refusal(401, "webhook_signature_invalid", "webhook signature does not match the body, or its timestamp is outside the tolerance");
            System.Text.Json.JsonElement data;
            try { data = System.Text.Json.JsonDocument.Parse(body).RootElement.Clone(); }
            catch (System.Text.Json.JsonException) { throw Refusal(400, "webhook_payload_invalid", "webhook body is not JSON"); }
            var named = Header(EventHeader) ?? eventName ?? TypeOf(data);
            if (named == null) throw Refusal(400, "webhook_unknown_type", "the webhook names no event type");
            var kind = WebhookTypes.Successors.TryGetValue(named, out var next) ? next : named;
            var family = WebhookTypes.Types.TryGetValue(kind, out var f) ? f : null;
            if (family == null && strict) throw Refusal(400, "webhook_unknown_type", "unknown webhook event type " + kind);
            var delivery = Header(DeliveryHeader) ?? deliveryId;
            if (delivery == null && family == "management" && data.ValueKind == System.Text.Json.JsonValueKind.Object
                && data.TryGetProperty("id", out var id) && id.ValueKind == System.Text.Json.JsonValueKind.String) delivery = id.GetString();
            return new WebhookEvent(kind, family, delivery, data);
        }

        static BivrothaException Refusal(int status, string code, string message) =>
            new BivrothaException(status, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["error"] = code, ["message"] = message }));

        // The type of a body that carries no X-Bivrotha-Event (journey sends, or a bare signature).
        static string? TypeOf(System.Text.Json.JsonElement d)
        {
            if (d.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
            string? S(string k) => d.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
            if (S("type") is { } t) return t;
            if (S("source") == "bivrotha" && (S("status") == "firing" || S("status") == "resolved")) return "alert." + S("status");
            if (S("name") == "journey.send")
                return d.TryGetProperty("attributes", out var a) && a.ValueKind == System.Text.Json.JsonValueKind.Object && a.TryGetProperty("reason", out _)
                    ? "journey.message_failed" : "journey.message_sent";
            return S("kind") is { } k && d.TryGetProperty("change_id", out _) ? k : null;
        }
    }

    /// <summary>A verified webhook: its type, the family that sends it (null for a type this SDK version does not know), the delivery id and the parsed body.</summary>
    public sealed class WebhookEvent
    {
        public string Type { get; }
        public string? Family { get; }
        public string? DeliveryId { get; }
        public System.Text.Json.JsonElement Data { get; }
        public WebhookEvent(string type, string? family, string? deliveryId, System.Text.Json.JsonElement data) { Type = type; Family = family; DeliveryId = deliveryId; Data = data; }
    }
}
