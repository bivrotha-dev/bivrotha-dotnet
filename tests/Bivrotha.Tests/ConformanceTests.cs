using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Bivrotha;
using Xunit;

public class ConformanceTests
{
    // testdata/ is the mirror's copy; ../py/ is the monorepo original.
    static string FixturePath([System.Runtime.CompilerServices.CallerFilePath] string here = "")
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "../.."));
        var mirror = Path.Combine(root, "testdata/conformance.json");
        return File.Exists(mirror) ? mirror : Path.Combine(root, "../conformance.json");
    }

    static readonly JsonElement Cases = JsonDocument.Parse(File.ReadAllText(FixturePath())).RootElement.GetProperty("server").GetProperty("cases");

    public static IEnumerable<object[]> Names() =>
        Cases.EnumerateArray().SelectMany(c => new[] { new object[] { c.GetProperty("name").GetString()!, "fake" }, new object[] { c.GetProperty("name").GetString()!, "live" } });

    record Seen(string Path, string? Auth, string? Key, JsonElement Body);

    // In-process fake edge: records each request and answers with the case's status codes,
    // or (live) forwards to the real edge and relays its answer.
    sealed class Edge : HttpMessageHandler
    {
        public readonly List<Seen> Got = new();
        public Func<int, Task<HttpResponseMessage>> Answer = null!;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var b = r.Content == null ? "" : await r.Content.ReadAsStringAsync(ct);
            string? H(string n) => r.Headers.TryGetValues(n, out var v) ? v.First() : null;
            Got.Add(new Seen(r.RequestUri!.AbsolutePath, H("authorization"), H("idempotency-key"), b == "" ? default : JsonDocument.Parse(b).RootElement));
            return await Answer(Got.Count - 1);
        }
    }

    static bool Subset(JsonElement want, JsonElement got)
    {
        if (want.ValueKind == JsonValueKind.Object)
            return got.ValueKind == JsonValueKind.Object && want.EnumerateObject().All(p => got.TryGetProperty(p.Name, out var g) && Subset(p.Value, g));
        if (want.ValueKind == JsonValueKind.Array)
        {
            if (got.ValueKind != JsonValueKind.Array || want.GetArrayLength() != got.GetArrayLength()) return false;
            return want.EnumerateArray().Zip(got.EnumerateArray(), Subset).All(x => x);
        }
        if (want.ValueKind == JsonValueKind.String) return got.ValueKind == JsonValueKind.String && want.GetString() == got.GetString();
        return want.GetRawText() == got.GetRawText();
    }

    static string? Str(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Conformance(string name, string mode)
    {
        var c = Cases.EnumerateArray().First(x => x.GetProperty("name").GetString() == name);
        string? edgeUrl = Environment.GetEnvironmentVariable("BV_EDGE_URL"), propId = Environment.GetEnvironmentVariable("BV_PROPERTY_ID"), secret = Environment.GetEnvironmentVariable("BV_PROPERTY_SECRET");
        var live = mode == "live";
        if (live && !(edgeUrl != null && propId != null && secret != null && c.TryGetProperty("live", out var l) && l.GetBoolean()))
            return; // live cases need BV_EDGE_URL, BV_PROPERTY_ID, BV_PROPERTY_SECRET

        var edge = new Edge();
        var upstream = new HttpClient();
        edge.Answer = async i =>
        {
            if (!live) return new HttpResponseMessage((HttpStatusCode)c.GetProperty("responses")[i].GetInt32()) { Content = new StringContent("{}") };
            var s = edge.Got[i];
            var up = new HttpRequestMessage(HttpMethod.Post, edgeUrl!.TrimEnd('/') + s.Path) { Content = new StringContent(s.Body.GetRawText(), System.Text.Encoding.UTF8, "application/json") };
            up.Headers.Add("x-bivrotha-property", propId);
            up.Headers.Add("x-bivrotha-secret", secret);
            if (s.Key != null) up.Headers.Add("idempotency-key", s.Key);
            return await upstream.SendAsync(up);
        };
        var cl = new BivrothaClient(new BivrothaOptions
        {
            BaseUrl = "http://edge.test", ApiKey = live ? secret : "k", PropertyId = live ? propId : null,
            Http = new HttpClient(edge), Sleep = (_, _) => Task.CompletedTask,
        });
        if (c.GetProperty("consent").ValueKind == JsonValueKind.Array)
            cl.SetConsent(c.GetProperty("consent").EnumerateArray().Select(x => x.GetString()!).ToArray());

        Exception? err = null;
        foreach (var call in c.GetProperty("calls").EnumerateArray())
        {
            try
            {
                switch (Str(call, "op"))
                {
                    case "track":
                        var subj = call.GetProperty("subject");
                        await cl.TrackAsync(new Event
                        {
                            Name = Str(call, "event")!, Purpose = Str(call, "purpose"),
                            Props = JsonSerializer.Deserialize<Dictionary<string, object?>>(call.GetProperty("props").GetRawText()),
                            Subject = new Subject { AccountId = Str(subj, "accountId"), AnonymousId = Str(subj, "anonymousId") },
                        });
                        break;
                    case "batch":
                        await cl.BatchAsync(call.GetProperty("events").EnumerateArray().Select(e => new Event { Name = Str(e, "event")!, Purpose = Str(e, "purpose") }).ToList());
                        break;
                    default:
                        var ct = call.TryGetProperty("contact", out var x) ? new Contact { Email = Str(x, "email"), Phone = Str(x, "phone") } : null;
                        await cl.IdentifyAsync(new Subject { AccountId = Str(call, "accountId") }, ct);
                        break;
                }
            }
            catch (Exception e) { err = e; }
        }

        var got = edge.Got;
        Assert.Equal(c.GetProperty("requests").GetInt32(), got.Count);
        if (c.TryGetProperty("errorStatus", out var es)) Assert.Equal(es.GetInt32(), Assert.IsType<BivrothaException>(err).Status);
        else Assert.Null(err);
        if (c.TryGetProperty("sameIdempotencyKey", out var sk) && sk.GetBoolean()) { Assert.NotNull(got[0].Key); Assert.Equal(got[0].Key, got[1].Key); }
        if (Str(c, "path") is string path)
        {
            Assert.Equal(path, got[0].Path);
            if (!live) Assert.Equal("Bearer k", got[0].Auth);
        }
        if (c.TryGetProperty("uuidv7", out var u) && u.GetBoolean())
            Assert.Matches(new Regex("^[0-9a-f]{8}-[0-9a-f]{4}-7[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$"), Str(got[0].Body, "eventId")!);
        if (c.TryGetProperty("body", out var body)) Assert.True(Subset(body, got[0].Body), got[0].Body.GetRawText());
        if (c.TryGetProperty("batchEvents", out var be))
            Assert.Equal(be.EnumerateArray().Select(x => x.GetString()), got[0].Body.GetProperty("events").EnumerateArray().Select(x => Str(x, "eventName")));
    }

    static JsonElement Section(string name) =>
        JsonDocument.Parse(File.ReadAllText(FixturePath())).RootElement.GetProperty(name).GetProperty("cases").Clone();

    public static IEnumerable<object[]> ConsentErrorNames() => Section("consentErrors").EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });
    public static IEnumerable<object[]> ConsentGetNames() => Section("consentGet").EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });

    // Fake edge for the consent sections: answers `responses` ({status, headers?, body}) in order.
    sealed class Scripted : HttpMessageHandler
    {
        public readonly List<(string Method, string Path, JsonElement Body)> Got = new();
        public List<JsonElement> Responses = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var b = r.Content == null ? "" : await r.Content.ReadAsStringAsync(ct);
            // the raw path: the Uri keeps %3A as written
            var raw = r.RequestUri!.OriginalString;
            raw = raw.Substring(raw.IndexOf('/', raw.IndexOf("//", StringComparison.Ordinal) + 2));
            Got.Add((r.Method.Method, raw, b == "" ? default : JsonDocument.Parse(b).RootElement.Clone()));
            var x = Responses[Math.Min(Got.Count, Responses.Count) - 1];
            var res = new HttpResponseMessage((HttpStatusCode)x.GetProperty("status").GetInt32())
            {
                Content = new StringContent(x.GetProperty("body").GetRawText(), System.Text.Encoding.UTF8, "application/json"),
            };
            if (x.TryGetProperty("headers", out var hs))
                foreach (var h in hs.EnumerateObject()) res.Headers.TryAddWithoutValidation(h.Name, h.Value.GetString());
            return res;
        }
    }

    static BivrothaClient Client(Scripted h) => new BivrothaClient(new BivrothaOptions
    {
        BaseUrl = "http://edge.test", ApiKey = "k", Http = new HttpClient(h), Sleep = (_, _) => Task.CompletedTask,
    });

    [Theory]
    [MemberData(nameof(ConsentErrorNames))]
    public async Task ConsentErrors(string name)
    {
        var c = Section("consentErrors").EnumerateArray().First(x => x.GetProperty("name").GetString() == name);
        var h = new Scripted { Responses = c.GetProperty("responses").EnumerateArray().Select(x => x.Clone()).ToList() };
        var call = c.GetProperty("call");
        var e = await Assert.ThrowsAnyAsync<BivrothaException>(() =>
            Client(h).RevokeAsync(call.GetProperty("subject").GetString()!, null, call.GetProperty("erase").GetBoolean()));
        var want = c.GetProperty("error");
        Assert.Equal(want.GetProperty("status").GetInt32(), e.Status);
        Assert.Equal(want.GetProperty("code").GetString(), e.Code);
        if (want.TryGetProperty("message", out var m)) Assert.EndsWith(m.GetString()!, e.Message);
        if (want.TryGetProperty("retryAfter", out var ra)) Assert.Equal(ra.GetInt32(), e.RetryAfter);
        Assert.Equal(c.GetProperty("requests").GetInt32(), h.Got.Count);
        var req = c.GetProperty("request");
        Assert.Equal(req.GetProperty("method").GetString(), h.Got[0].Method);
        Assert.Equal(req.GetProperty("path").GetString(), h.Got[0].Path);
        Assert.True(Subset(req.GetProperty("body"), h.Got[0].Body), h.Got[0].Body.GetRawText());
    }

    [Theory]
    [MemberData(nameof(ConsentGetNames))]
    public async Task ConsentGet(string name)
    {
        var c = Section("consentGet").EnumerateArray().First(x => x.GetProperty("name").GetString() == name);
        var h = new Scripted
        {
            Responses = new List<JsonElement> { JsonDocument.Parse($"{{\"status\":{c.GetProperty("status").GetInt32()},\"body\":{c.GetProperty("response").GetRawText()}}}").RootElement.Clone() },
        };
        var got = await Client(h).GetConsentAsync(c.GetProperty("call").GetProperty("subject").GetString()!);
        Assert.Equal(c.GetProperty("request").GetProperty("method").GetString(), h.Got.Single().Method);
        Assert.Equal(c.GetProperty("request").GetProperty("path").GetString(), h.Got.Single().Path);
        Assert.True(Subset(c.GetProperty("result"), got) && Subset(got, c.GetProperty("result")), got.GetRawText());
    }

    [Fact]
    public async Task PropertySecretUsesHeaders()
    {
        var edge = new Edge { Answer = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)) };
        HttpRequestMessage? seen = null;
        var spy = new Spy(edge, r => seen = r);
        var cl = new BivrothaClient(new BivrothaOptions { BaseUrl = "http://e", ApiKey = "s", PropertyId = "p", Http = new HttpClient(spy) });
        cl.SetConsent("analytics");
        await cl.TrackAsync(new Event { Name = "x" });
        Assert.Equal("p", seen!.Headers.GetValues("x-bivrotha-property").Single());
        Assert.Equal("s", seen.Headers.GetValues("x-bivrotha-secret").Single());
        Assert.False(seen.Headers.Contains("authorization"));
    }

    sealed class Spy(HttpMessageHandler inner, Action<HttpRequestMessage> on) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) { on(r); return base.SendAsync(r, ct); }
    }
}
