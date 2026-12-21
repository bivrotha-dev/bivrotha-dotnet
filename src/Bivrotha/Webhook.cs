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
    }
}
