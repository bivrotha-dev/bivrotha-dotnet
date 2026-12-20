using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Bivrotha;
using Xunit;

// The management section of sdk/conformance.json against a recording app host.
public class ManagementTests
{
    sealed class Rec : HttpMessageHandler
    {
        public string? Url;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Url = r.RequestUri!.AbsoluteUri;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{}") });
        }
    }

    [Fact]
    public async Task OrgIsSentFirstOnManagementCalls()
    {
        var rec = new Rec();
        var cl = new BivrothaClient(new BivrothaOptions
        {
            TokenUrl = "http://app.test/api/oauth/token", ApiKey = "k", Org = "o1", Http = new HttpClient(rec),
        });
        await cl.RefundsAsync("e1");
        Assert.Equal("http://app.test/api/v1/events/refunds?orgId=o1&eventId=e1", rec.Url);
    }

    [Fact]
    public async Task JobsWaitTimesOutWhileTheJobIsStillRunning()
    {
        var app = new App { Exchanges = JsonDocument.Parse("[{\"request\":{},\"status\":200,\"response\":{\"id\":\"j1\",\"status\":\"running\"}}]").RootElement };
        var cl = new BivrothaClient(new BivrothaOptions
        {
            TokenUrl = "http://app.test/api/oauth/token", ApiKey = "k", Http = new HttpClient(app),
        });
        var e = await Assert.ThrowsAsync<BivrothaException>(() =>
            cl.Jobs.WaitAsync("j1", TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(1)));
        Assert.Equal("job_wait_timeout", e.Code);
        Assert.Equal(0, e.Status);
    }

    static string FixturePath([System.Runtime.CompilerServices.CallerFilePath] string here = "")
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "../.."));
        var mirror = Path.Combine(root, "testdata/conformance.json");
        return File.Exists(mirror) ? mirror : Path.Combine(root, "../conformance.json");
    }

    // The management cases and the jobs cases share one format.
    // catalog: only the MK-44 cases (changes, effects); the rest of the section is node-only so far.
    static readonly List<JsonElement> Cases = new[] { "management", "jobs", "catalog" }
        .SelectMany(sec => JsonDocument.Parse(File.ReadAllText(FixturePath())).RootElement.GetProperty(sec).GetProperty("cases").EnumerateArray().Select(x => x.Clone())
            .Where(x => sec != "catalog" || System.Text.RegularExpressions.Regex.IsMatch(x.GetProperty("name").GetString()!, "^(changes |upsert sends effects|upsert leaves effects|import posts effects)")))
        .ToList();

    public static IEnumerable<object[]> Names() => Cases.Select(c => new object[] { c.GetProperty("name").GetString()! });

    // Key-order independent comparison text.
    static string Canon(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => "{" + string.Join(",", e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => JsonSerializer.Serialize(p.Name) + ":" + Canon(p.Value))) + "}",
        JsonValueKind.Array => "[" + string.Join(",", e.EnumerateArray().Select(Canon)) + "]",
        JsonValueKind.Undefined => "null",
        _ => e.GetRawText(),
    };

    // Every field of want is in got (extra response fields are fine).
    static bool Within(JsonElement want, JsonElement got)
    {
        switch (want.ValueKind)
        {
            case JsonValueKind.Object:
                return got.ValueKind == JsonValueKind.Object && want.EnumerateObject().All(p =>
                    got.TryGetProperty(p.Name, out var g) ? Within(p.Value, g) : p.Value.ValueKind == JsonValueKind.Null);
            case JsonValueKind.Array:
                return got.ValueKind == JsonValueKind.Array && got.GetArrayLength() == want.GetArrayLength() &&
                    want.EnumerateArray().Zip(got.EnumerateArray(), (a, b) => Within(a, b)).All(x => x);
            case JsonValueKind.Null:
                return got.ValueKind == JsonValueKind.Null || got.ValueKind == JsonValueKind.Undefined;
            default:
                return Canon(want) == Canon(got);
        }
    }

    sealed class App : HttpMessageHandler
    {
        public readonly List<string> Got = new();
        public JsonElement Exchanges;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var x = Exchanges[Math.Min(Got.Count, Exchanges.GetArrayLength() - 1)];
            var q = new Dictionary<string, string>();
            foreach (var kv in r.RequestUri!.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var p = kv.Split('=', 2);
                q[Uri.UnescapeDataString(p[0])] = Uri.UnescapeDataString(p.Length > 1 ? p[1] : "");
            }
            var seen = new Dictionary<string, object?> { ["method"] = r.Method.Method, ["path"] = r.RequestUri.AbsolutePath, ["query"] = q };
            if (r.Content != null) seen["body"] = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct)).RootElement;
            Got.Add(Canon(JsonSerializer.SerializeToElement(seen)));
            var resp = x.GetProperty("response");
            return new HttpResponseMessage((System.Net.HttpStatusCode)x.GetProperty("status").GetInt32())
            {
                Content = new StringContent(resp.ValueKind == JsonValueKind.Null ? "" : resp.GetRawText(), Encoding.UTF8, "application/json"),
            };
        }
    }

    static Dictionary<string, string?> Strs(JsonElement call, params string[] keys) =>
        keys.Where(k => call.TryGetProperty(k, out _)).ToDictionary(k => k, k =>
        {
            var v = call.GetProperty(k);
            return (string?)(v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText());
        });

    static async Task<JsonElement> Collect(IAsyncEnumerable<JsonElement> items)
    {
        var all = new List<JsonElement>();
        await foreach (var it in items) all.Add(it);
        return JsonSerializer.SerializeToElement(all);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Conformance(string name)
    {
        var c = Cases.First(x => x.GetProperty("name").GetString() == name);
        var app = new App { Exchanges = c.GetProperty("exchanges") };
        // ApiKey skips the OAuth exchange; the token URL only names the app host.
        var cl = new BivrothaClient(new BivrothaOptions
        {
            BaseUrl = "http://edge.test", TokenUrl = "http://app.test/api/oauth/token", ApiKey = "k",
            Http = new HttpClient(app), Sleep = (_, _) => Task.CompletedTask,
            // OP-12: a case may build the client with the data-space environment, sent next to the org
            Org = c.GetProperty("call").TryGetProperty("adminEnvironment", out _) ? c.GetProperty("call").GetProperty("orgId").GetString() : null,
            Environment = c.GetProperty("call").TryGetProperty("adminEnvironment", out var ae) ? ae.GetString() : null,
        });
        var call = c.GetProperty("call");
        var key = call.TryGetProperty("key", out var k) ? k.GetString()! : "";
        Func<Task<JsonElement>> run = call.GetProperty("op").GetString() switch
        {
            "aspects.list" => () => cl.Aspects.ListAsync(Strs(call, "search", "domain", "sensitivity", "limit", "cursor", "type", "origin")),
            "aspects.all" => () => Collect(cl.Aspects.AllAsync(Strs(call, "search", "domain", "sensitivity", "limit"))),
            "aspects.get" => () => cl.Aspects.GetAsync(key, call.TryGetProperty("depth", out var d) ? d.GetInt32() : null,
                call.TryGetProperty("types", out var ty) ? ty.GetString() : null, call.TryGetProperty("minWeight", out var mw) ? mw.GetDouble() : null),
            "aspects.setOverride" => () => cl.Aspects.SetOverrideAsync(key, call.GetProperty("override")),
            "aspects.clearOverride" => async () => { await cl.Aspects.ClearOverrideAsync(key); return default; },
            "paginate" => async () =>
            {
                var q = call.GetProperty("query").EnumerateObject().ToDictionary(p => p.Name, p => (string?)p.Value.GetString());
                var before = q.ToList();
                var r = await Collect(cl.PaginateAsync(call.GetProperty("path").GetString()!, q));
                Assert.Equal(before, q.ToList()); // the caller's query is never changed
                return r;
            },
            "billing" => () => cl.BillingAsync(),
            "tombstone.get" => () => cl.GetTombstoneAsync(call.GetProperty("subject").GetString()!),
            "tombstone.lift" => () => cl.LiftTombstoneAsync(call.GetProperty("subject").GetString()!, call.GetProperty("reason").GetString()!),
            "catalog.changes" => () => cl.CatalogChangesAsync(call.TryGetProperty("catalog", out var cat) ? cat.GetString() : null,
                call.TryGetProperty("kind", out var kd) ? kd.GetString() : null, call.TryGetProperty("after", out var af) ? af.GetInt64() : null,
                call.TryGetProperty("limit", out var lm) ? lm.GetInt32() : null),
            "catalog.upsert" => async () =>
            {
                var items = call.GetProperty("items").EnumerateArray().Select(x => (object)x.Clone()).ToList();
                var (up, del) = await cl.CatalogUpsertAsync(items, call.TryGetProperty("catalog", out var uc) ? uc.GetString()! : "default",
                    call.TryGetProperty("mode", out var um) ? um.GetString()! : "upsert", default, call.TryGetProperty("effects", out var ue) ? ue.GetString() : null);
                return JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["upserted"] = up, ["deleted"] = del });
            },
            "catalog.import" => () => cl.CatalogImportAsync(call.GetProperty("url").GetString()!,
                call.EnumerateObject().Where(p => p.Name is not ("op" or "url")).ToDictionary(p => p.Name, p => (object?)p.Value.Clone())),
            "catalog.delete" => async () => JsonSerializer.SerializeToElement(new { deleted = await cl.CatalogDeleteAsync(
                call.GetProperty("ids").EnumerateArray().Select(x => x.GetString()!).ToList(), call.TryGetProperty("catalog", out var dc) ? dc.GetString()! : "default",
                call.TryGetProperty("reason", out var dr) ? dr.GetString() : null) }),
            "jobs.list" => () => cl.Jobs.ListAsync(Strs(call, "kind", "status", "limit", "cursor")),
            "jobs.get" => () => cl.Jobs.GetAsync(call.GetProperty("id").GetString()!),
            "jobs.cancel" => () => cl.Jobs.CancelAsync(call.GetProperty("id").GetString()!),
            "jobs.wait" => () => cl.Jobs.WaitAsync(call.GetProperty("id").GetString()!,
                call.TryGetProperty("timeoutMs", out var tm) ? TimeSpan.FromMilliseconds(tm.GetDouble()) : null,
                call.TryGetProperty("intervalMs", out var im) ? TimeSpan.FromMilliseconds(im.GetDouble()) : null),
            "vocabulary.install" => () => cl.InstallVocabularyAsync(call.TryGetProperty("version", out var ver) ? ver.GetString()! : "v1",
                call.TryGetProperty("merge", out var mg) && mg.GetBoolean(), call.TryGetProperty("pack", out var pk) ? pk.GetString() : null),
            "members.tokens" => async () => // list, then end one token when the case names it
            {
                var uid = call.GetProperty("userId").GetString()!;
                var org = new Dictionary<string, object?> { ["orgId"] = call.GetProperty("orgId").GetString() };
                var list = await cl.MembersTokensAsync(uid, org);
                return call.TryGetProperty("revoke", out var rv) ? await cl.MembersRevokeTokenAsync(uid, rv.GetString()!, org) : list;
            },
            "recommend.bulk.download" => async () => JsonSerializer.SerializeToElement(await cl.RecommendBulkDownloadAsync(call.GetProperty("id").GetString()!)),
            var op when MgmtOps.Ops.Contains(op!) => () => MgmtOps.Call(cl, call),
            var op => throw new InvalidOperationException("no .NET client method for op " + op), // fail, never skip
        };
        if (c.TryGetProperty("error", out var want))
        {
            var e = await Assert.ThrowsAnyAsync<BivrothaException>(run);
            Assert.Equal(want.GetProperty("status").GetInt32(), e.Status);
            Assert.Equal(want.GetProperty("code").GetString(), e.Code);
            if (want.TryGetProperty("requiredPlan", out var plan))
            {
                var pe = Assert.IsType<PlanUpgradeRequiredException>(e);
                Assert.Equal(plan.GetString(), pe.RequiredPlan);
                Assert.Equal(want.GetProperty("feature").GetString(), pe.Feature);
            }
            if (e.Code == "invalid_cursor") Assert.IsType<InvalidCursorException>(e);
        }
        else
        {
            var got = await run();
            Assert.True(Within(c.GetProperty("result"), got), "result " + Canon(got) + ", want " + Canon(c.GetProperty("result")));
        }
        var wantReqs = c.GetProperty("exchanges").EnumerateArray().Select(x =>
        {
            var r = x.GetProperty("request").EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value);
            r.TryAdd("query", new Dictionary<string, string>());
            return Canon(JsonSerializer.SerializeToElement(r));
        });
        Assert.Equal(wantReqs, app.Got);
    }
}
