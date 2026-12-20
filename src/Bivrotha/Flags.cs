// Flags ruleset v2 evaluation, mirroring engine/crates/experiment and sdk/py/bivrotha/flags.py.
// Pure: no I/O. sdk/flags-v2-vectors.json pins every SDK to the same answers.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Bivrotha
{
    /// <summary>A decision: the variant key, its typed value (JSON), and whether it was random.</summary>
    public sealed class FlagDecision
    {
        public string Variant { get; }
        public JsonElement Value { get; }
        public bool Exposure { get; }
        /// <summary>evaluated, default, no_consent or unknown_flag (null from Flags.Evaluate).</summary>
        public string? Reason { get; }

        public FlagDecision(string variant, JsonElement value, bool exposure, string? reason)
        {
            Variant = variant; Value = value; Exposure = exposure; Reason = reason;
        }

        internal FlagDecision WithReason(string r) => new FlagDecision(Variant, Value, Exposure, r);

        internal static FlagDecision Miss(string fallback, string reason) =>
            new FlagDecision(fallback, Flags.Str(fallback), false, reason);
    }

    public static class Flags
    {
        static readonly Regex Rfc3339 = new Regex(
            @"^(\d{4})-(\d{2})-(\d{2})[Tt ](\d{2}):(\d{2}):(\d{2})(\.\d+)?(Z|z|[+-]\d{2}:\d{2})$");

        /// <summary>FNV-1a 64 over salt, flag and subject (each followed by 0xff); top 53 bits as [0, 1).</summary>
        public static double Bucket(string salt, string flag, string subject)
        {
            ulong h = 0xcbf29ce484222325;
            foreach (var part in new[] { salt, flag, subject })
            {
                foreach (var b in Encoding.UTF8.GetBytes(part)) h = unchecked((h ^ b) * 0x100000001b3);
                h = unchecked((h ^ 0xff) * 0x100000001b3);
            }
            return (h >> 11) / 9007199254740992.0;
        }

        internal static JsonElement Str(string s) => JsonDocument.Parse(JsonSerializer.Serialize(s)).RootElement.Clone();

        static bool IsNum(JsonElement v) => v.ValueKind == JsonValueKind.Number;
        static bool IsBool(JsonElement v) => v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False;
        static bool Missing(JsonElement v) => v.ValueKind == JsonValueKind.Undefined || v.ValueKind == JsonValueKind.Null;

        /// <summary>JSON equality: numbers by value, never a bool against a number.</summary>
        static bool Same(JsonElement a, JsonElement b)
        {
            if (IsNum(a) && IsNum(b)) return a.GetDouble() == b.GetDouble();
            if (IsNum(a) || IsNum(b) || IsBool(a) != IsBool(b)) return false;
            if (a.ValueKind != b.ValueKind) return false;
            return a.ValueKind == JsonValueKind.String ? a.GetString() == b.GetString() : a.GetRawText() == b.GetRawText();
        }

        static JsonElement Get(JsonElement o, string name) =>
            o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) ? v : default;

        static IEnumerable<JsonElement> Arr(JsonElement v) =>
            v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : Enumerable.Empty<JsonElement>();

        /// <summary>RFC 3339 to Unix ms; null when malformed (the bound is then ignored, like the engine).</summary>
        public static long? ParseRfc3339Ms(string? s)
        {
            if (s == null) return null;
            var m = Rfc3339.Match(s);
            if (!m.Success) return null;
            var tz = m.Groups[8].Value.ToUpperInvariant() == "Z" ? "+00:00" : m.Groups[8].Value;
            var iso = $"{m.Groups[1].Value}-{m.Groups[2].Value}-{m.Groups[3].Value}T{m.Groups[4].Value}:{m.Groups[5].Value}:{m.Groups[6].Value}{tz}";
            if (!DateTimeOffset.TryParseExact(iso, "yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var t)) return null;
            var frac = (m.Groups[7].Success ? m.Groups[7].Value.Substring(1) : "").PadRight(3, '0').Substring(0, 3);
            return t.ToUnixTimeSeconds() * 1000 + int.Parse(frac, CultureInfo.InvariantCulture);
        }

        static bool AnyIn(JsonElement actual, IList<JsonElement> wants) =>
            (actual.ValueKind == JsonValueKind.Array ? actual.EnumerateArray().ToList() : new List<JsonElement> { actual })
            .Any(x => wants.Any(w => Same(x, w)));

        /// <summary>One targeting condition; a missing attribute only satisfies the negative operators.</summary>
        public static bool Matches(JsonElement c, JsonElement ctx)
        {
            var attr = Get(c, "attr").ValueKind == JsonValueKind.String ? Get(c, "attr").GetString()! : "";
            var op = Get(c, "op").ValueKind == JsonValueKind.String ? Get(c, "op").GetString()! : "";
            var want = Get(c, "value");
            JsonElement actual;
            if (attr == "audience") actual = Get(ctx, "segments").ValueKind == JsonValueKind.Array ? Get(ctx, "segments") : Parse("[]");
            else if (attr == "environment") actual = Get(ctx, "environment");
            else if (attr == "subject") actual = Missing(Get(ctx, "subject")) ? Str("") : Get(ctx, "subject");
            else if (attr.StartsWith("trait.", StringComparison.Ordinal)) actual = Get(Get(ctx, "traits"), attr.Substring(6));
            else actual = default;
            var missing = Missing(actual);
            if (op == "exists" || op == "known") return !missing;
            if (op == "not_exists" || op == "unknown") return missing;
            var wants = want.ValueKind == JsonValueKind.Array ? want.EnumerateArray().ToList() : new List<JsonElement> { want };
            if (op == "not_in" || op == "neq") return missing || !AnyIn(actual, wants);
            if (missing) return false;
            switch (op)
            {
                case "in":
                case "eq":
                    return AnyIn(actual, wants);
                case "gt":
                case "gte":
                case "lt":
                case "lte":
                    int o;
                    if (IsNum(actual) && IsNum(want)) o = actual.GetDouble().CompareTo(want.GetDouble());
                    else if (actual.ValueKind == JsonValueKind.String && want.ValueKind == JsonValueKind.String)
                        o = string.CompareOrdinal(actual.GetString(), want.GetString());
                    else return false;
                    return op == "gt" ? o > 0 : op == "gte" ? o >= 0 : op == "lt" ? o < 0 : o <= 0;
                case "contains":
                    if (actual.ValueKind == JsonValueKind.String)
                        return want.ValueKind == JsonValueKind.String && actual.GetString()!.Contains(want.GetString()!);
                    return actual.ValueKind == JsonValueKind.Array && actual.EnumerateArray().Any(x => Same(x, want));
                default:
                    return false;
            }
        }

        internal static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

        /// <summary>
        /// ctx is a JSON object: subject, personalization, segments, traits, environment, now (Unix ms;
        /// absent = no schedule), the shape of the shared vectors.
        /// </summary>
        public static FlagDecision Evaluate(JsonElement flag, JsonElement ctx)
        {
            var variants = Arr(Get(flag, "variants")).ToList();
            double W(JsonElement v) => IsNum(Get(v, "weight")) ? Get(v, "weight").GetDouble() : 0;
            FlagDecision Decide(string key, bool exposure)
            {
                var v = variants.Where(x => Get(x, "key").ValueKind == JsonValueKind.String && Get(x, "key").GetString() == key)
                    .Select(x => Get(x, "value")).FirstOrDefault();
                return new FlagDecision(key, Missing(v) ? Str(key) : v, exposure, null);
            }
            var defKey = Get(flag, "default_variant").ValueKind == JsonValueKind.String ? Get(flag, "default_variant").GetString()! : "control";
            var dflt = Decide(defKey, false);
            var total = variants.Sum(W);
            var subject = Get(ctx, "subject").ValueKind == JsonValueKind.String ? Get(ctx, "subject").GetString()! : "";
            if (Get(ctx, "personalization").ValueKind != JsonValueKind.True || Get(flag, "enabled").ValueKind != JsonValueKind.True
                || total == 0 || subject.Length == 0) return dflt;
            var envs = Arr(Get(flag, "environments")).ToList();
            if (envs.Count > 0 && !envs.Any(e => Same(e, Get(ctx, "environment")))) return dflt;
            if (IsNum(Get(ctx, "now")))
            {
                var now = Get(ctx, "now").GetDouble();
                long? Bound(string k) => Get(flag, k).ValueKind == JsonValueKind.String ? ParseRfc3339Ms(Get(flag, k).GetString()) : null;
                var start = Bound("start_at");
                var end = Bound("end_at");
                if ((start != null && now < start) || (end != null && now >= end)) return dflt;
            }
            var key = Get(flag, "key").ValueKind == JsonValueKind.String ? Get(flag, "key").GetString()! : "";
            FlagDecision Split(double pct)
            {
                if (Bucket("rollout", key, subject) * 100 >= Math.Min(100.0, Math.Max(0.0, pct))) return dflt;
                var at = Bucket("variant", key, subject) * total;
                foreach (var v in variants)
                {
                    if (at < W(v)) return Decide(Get(v, "key").GetString()!, true);
                    at -= W(v);
                }
                return dflt;
            }
            double Pct(JsonElement o) => IsNum(Get(o, "rollout_pct")) ? Get(o, "rollout_pct").GetDouble() : 100.0;
            foreach (var r in Arr(Get(flag, "rules")))
            {
                if (!Arr(Get(r, "conditions")).All(c => Matches(c, ctx))) continue;
                if (Get(r, "variant").ValueKind == JsonValueKind.String) return Decide(Get(r, "variant").GetString()!, false);
                return Split(Pct(r));
            }
            var aud = Get(flag, "audience");
            if (aud.ValueKind == JsonValueKind.String && aud.GetString()!.Length > 0
                && !Arr(Get(ctx, "segments")).Any(s => Same(s, aud))) return dflt;
            return Split(Pct(flag));
        }
    }
}
