using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Bivrotha;
using Xunit;

public class FlagsTests
{
    static JsonElement Vectors([CallerFilePath] string here = "")
    {
        var dir = Path.GetDirectoryName(here)!;
        var mirror = Path.Combine(dir, "../../testdata/flags-v2-vectors.json");
        var path = File.Exists(mirror) ? mirror : Path.Combine(dir, "../../../flags-v2-vectors.json");
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone();
    }

    [Fact]
    public void SharedV2Vectors()
    {
        var v = Vectors();
        foreach (var b in v.GetProperty("bucket").EnumerateArray())
        {
            var got = Flags.Bucket(b.GetProperty("salt").GetString()!, b.GetProperty("flag").GetString()!,
                b.GetProperty("subject").GetString()!);
            Assert.Equal(b.GetProperty("value").GetString(), got.ToString("F12", CultureInfo.InvariantCulture));
        }
        var flags = v.GetProperty("flags").EnumerateArray().ToDictionary(f => f.GetProperty("key").GetString()!);
        foreach (var c in v.GetProperty("cases").EnumerateArray())
        {
            var d = Flags.Evaluate(flags[c.GetProperty("flag").GetString()!], c.GetProperty("ctx"));
            var want = c.GetProperty("expect");
            Assert.Equal(want.GetProperty("variant").GetString(), d.Variant);
            Assert.Equal(want.GetProperty("exposure").GetBoolean(), d.Exposure);
            // semantic compare: the vectors file is indented, the SDK serializes compactly
            Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(
                System.Text.Json.Nodes.JsonNode.Parse(want.GetProperty("value").GetRawText()),
                System.Text.Json.Nodes.JsonNode.Parse(d.Value.GetRawText())), $"value for {c.GetProperty("flag").GetString()}");
        }
        Assert.Equal(1_797_501_600_000L, Flags.ParseRfc3339Ms("2026-12-17T10:00:00Z"));
        Assert.Null(Flags.ParseRfc3339Ms("2026-13-01T00:00:00Z"));
    }

    sealed class Edge : HttpMessageHandler
    {
        public readonly List<string> Paths = new();
        public bool Down;
        public string Doc = "{}";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var path = r.RequestUri!.AbsolutePath;
            lock (Paths) Paths.Add($"{r.Method} {path}");
            var body = path == "/v1/flags" ? Doc
                : path == "/api/oauth/token" ? "{\"access_token\":\"jwt\",\"expires_in\":3600}"
                : "{\"revoked\":[\"collection_stopped\"]}";
            return Task.FromResult(new HttpResponseMessage(Down ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
                { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    // AJ-83: the epoch is part of the exposure memory's key: a raised epoch sends the exposure again
    [Fact]
    public async Task ARaisedEpochSendsTheExposureAgainAndTheSameEpochDoesNot()
    {
        string DocAt(int epoch) => "{\"environment\":\"prod\",\"flags\":[" + string.Join(",",
            Vectors().GetProperty("flags").EnumerateArray().Select(f =>
                f.GetRawText().TrimEnd('}') + ",\"epoch\":" + epoch + "}")) + "]}";
        var e = new Edge { Doc = DocAt(0) };
        var c = new BivrothaClient(new BivrothaOptions
        {
            BaseUrl = "https://edge.invalid", ClientId = "i", ClientSecret = "s", TokenUrl = "https://app.invalid/api/oauth/token",
            Http = new HttpClient(e), MaxRetries = -1, Sleep = (_, _) => Task.CompletedTask,
        });
        c.SetConsent("analytics", "personalization");
        int Exposures() { lock (e.Paths) return e.Paths.Count(p => p == "POST /v1/events"); }
        async Task Serve() { for (var i = 0; i < 2; i++) await c.FlagAsync("checkout", "acct-42"); }
        await Serve();
        Assert.Equal(1, Exposures());
        e.Doc = DocAt(1);
        await c.RefreshFlagsAsync();
        await Serve();
        Assert.Equal(2, Exposures());
        await c.RefreshFlagsAsync();
        await Serve();
        Assert.Equal(2, Exposures());
    }

    [Fact]
    public async Task ClientFlagsRevokeOfflineAndTokenUrl()
    {
        var e = new Edge { Doc = "{\"environment\":\"prod\",\"flags\":" + Vectors().GetProperty("flags").GetRawText() + "}" };
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("n"))).FullName;
        var c = new BivrothaClient(new BivrothaOptions
        {
            BaseUrl = "https://edge.invalid", ClientId = "i", ClientSecret = "s", TokenUrl = "https://app.invalid/api/oauth/token",
            Http = new HttpClient(e), MaxRetries = -1, OfflineDir = dir, Sleep = (_, _) => Task.CompletedTask,
        });
        Assert.Equal("control", await c.FlagAsync("checkout", "acct-42"));
        Assert.Empty(e.Paths);
        c.SetConsent("analytics", "personalization");
        var v = await c.FlagAsync("checkout", "acct-42");
        for (var i = 0; i < 20; i++) Assert.Equal(v, await c.FlagAsync("checkout", "acct-42"));
        Assert.Equal("POST /api/oauth/token", e.Paths[0]);
        Assert.Single(e.Paths, p => p == "GET /v1/flags");
        Assert.Single(e.Paths, p => p == "POST /v1/events");
        e.Down = true;
        Assert.True(await c.TrackAsync(new Event { Name = "a" }));
        Assert.Single(File.ReadAllLines(Path.Combine(dir, "bivrotha-outbox.jsonl")));
        e.Down = false;
        await c.TrackAsync(new Event { Name = "b" });
        Assert.Equal(0, await c.FlushOfflineAsync());
        var r = await c.RevokeAsync("u1", new[] { "analytics" }, erase: true);
        Assert.Equal("collection_stopped", r.GetProperty("revoked")[0].GetString());
    }
}
