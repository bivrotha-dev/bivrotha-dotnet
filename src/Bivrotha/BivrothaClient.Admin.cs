using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Bivrotha
{
    // Plumbing of the generated management methods (BivrothaClient.Admin.g.cs); see sdk/go/gen/mgmt_ops.json.
    public sealed partial class BivrothaClient
    {
        /// <summary>Per-op options: Body is none (params are the query), rest (params outside Query are the JSON body) or whole.</summary>
        sealed class MgmtOpt
        {
            public string Body = "none";
            public string[]? Query, Time;
            public Dictionary<string, string>? Fixed, Rename;
            public Dictionary<string, object?>? Defaults;
        }

        static bool IsNull(object? v) => v == null || (v is JsonElement e && (e.ValueKind == JsonValueKind.Null || e.ValueKind == JsonValueKind.Undefined));

        // A query value: a list is comma-joined, a bool is true/false.
        static string QStr(object? v) => v switch
        {
            null => "",
            string s => s,
            bool b => b ? "true" : "false",
            JsonElement e => e.ValueKind switch
            {
                JsonValueKind.String => e.GetString() ?? "",
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Null => "",
                JsonValueKind.Undefined => "",
                JsonValueKind.Array => string.Join(",", e.EnumerateArray().Select(x => QStr(x))),
                _ => e.GetRawText(),
            },
            System.Collections.IEnumerable list => string.Join(",", list.Cast<object?>().Select(x => QStr(x))),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => v.ToString() ?? "",
        };

        // ISO-8601 UTC with milliseconds; a value that does not parse is sent as it is.
        static object? IsoMs(object? v)
        {
            const string Fmt = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
            if (v is DateTime dt) return dt.ToUniversalTime().ToString(Fmt, CultureInfo.InvariantCulture);
            if (v is DateTimeOffset dto) return dto.UtcDateTime.ToString(Fmt, CultureInfo.InvariantCulture);
            var s = v is JsonElement e ? (e.ValueKind == JsonValueKind.String ? e.GetString() : null) : v as string;
            if (s != null && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t))
                return t.UtcDateTime.ToString(Fmt, CultureInfo.InvariantCulture);
            return v;
        }

        static Dictionary<string, object?> AdminParams(IDictionary<string, object?>? p, MgmtOpt o)
        {
            var r = new Dictionary<string, object?>();
            if (o.Defaults != null) foreach (var kv in o.Defaults) r[kv.Key] = kv.Value;
            if (p != null) foreach (var kv in p) r[kv.Key] = kv.Value;
            if (o.Time != null) foreach (var k in o.Time) if (r.TryGetValue(k, out var v) && !IsNull(v)) r[k] = IsoMs(v);
            return r;
        }

        // The query string params; with rest only the params named in o.Query go to it.
        static Dictionary<string, string?> AdminQuery(Dictionary<string, object?> p, MgmtOpt o, bool rest)
        {
            var q = new Dictionary<string, string?>();
            if (o.Fixed != null) foreach (var kv in o.Fixed) q[kv.Key] = kv.Value;
            foreach (var kv in p)
            {
                if (IsNull(kv.Value) || (rest && !(o.Query?.Contains(kv.Key) ?? false))) continue;
                q[o.Rename != null && o.Rename.TryGetValue(kv.Key, out var wire) ? wire : kv.Key] = QStr(kv.Value);
            }
            return q;
        }

        static string MgmtPath(string path, string[] args)
        {
            foreach (var a in args)
            {
                var i = path.IndexOf("{}", StringComparison.Ordinal);
                path = path.Substring(0, i) + Uri.EscapeDataString(a) + path.Substring(i + 2);
            }
            return path;
        }

        static string? WriteKey(string method) => method == "POST" || method == "PUT" || method == "PATCH" ? NewUuidV7() : null;

        Task<JsonElement> MgmtCallAsync(string method, string path, string[] args, IDictionary<string, object?>? @params, MgmtOpt o, CancellationToken ct)
        {
            var p = AdminParams(@params, o);
            object? body = o.Body == "rest" ? p.Where(kv => !(o.Query?.Contains(kv.Key) ?? false)).ToDictionary(kv => kv.Key, kv => kv.Value) : null;
            return SendAsync(new HttpMethod(method), Mgmt(MgmtPath(path, args), AdminQuery(p, o, o.Body != "none")), body, WriteKey(method), ct);
        }

        Task<JsonElement> MgmtBodyAsync(string method, string path, string[] args, object body, CancellationToken ct) =>
            SendAsync(new HttpMethod(method), Mgmt(MgmtPath(path, args)), body, WriteKey(method), ct);

        IAsyncEnumerable<JsonElement> MgmtPager(string path, IDictionary<string, object?>? @params, MgmtOpt o, CancellationToken ct) =>
            PaginateAsync(path, AdminQuery(AdminParams(@params, o), o, false), ct);

        /// <summary>
        /// The rows of a done bulk run, read from the NDJSON of its result link (no credential is sent to it).
        /// Throws code bulk_not_done while the run has no link.
        /// </summary>
        public async Task<IReadOnlyList<JsonElement>> RecommendBulkDownloadAsync(string id, CancellationToken ct = default)
        {
            var run = await RecommendBulkGetAsync(id, null, ct).ConfigureAwait(false);
            string? url = run.ValueKind == JsonValueKind.Object && run.TryGetProperty("resultUrl", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            if (string.IsNullOrEmpty(url))
                throw BivrothaException.Coded(409, "bulk_not_done", "run " + id + " has no result link yet");
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var res = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) throw new BivrothaException((int)res.StatusCode, "bulk results: HTTP " + (int)res.StatusCode);
            var text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
            return text.Split('\n').Where(l => l.Trim().Length > 0).Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();
        }

        /// <summary>POST /schemas/vocabulary for one named pack (core, app_lifecycle, live_commerce, marketplace).</summary>
        public Task<JsonElement> InstallVocabularyAsync(string version, bool merge, string? pack, CancellationToken ct = default) =>
            SendAsync(HttpMethod.Post, Mgmt("/schemas/vocabulary", new Dictionary<string, string?>
            {
                ["version"] = string.IsNullOrEmpty(version) ? "v1" : version,
                ["merge"] = merge ? "true" : null,
                ["pack"] = pack,
            }), null, null, ct);
    }
}
