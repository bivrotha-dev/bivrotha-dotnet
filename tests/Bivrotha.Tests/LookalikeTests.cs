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

// The lookalike and recommend sections of sdk/conformance.json against a recording handler.
public class LookalikeTests
{
    static string FixturePath([System.Runtime.CompilerServices.CallerFilePath] string here = "")
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "../.."));
        var mirror = Path.Combine(root, "testdata/conformance.json");
        return File.Exists(mirror) ? mirror : Path.Combine(root, "../conformance.json");
    }

    static readonly JsonElement Root = JsonDocument.Parse(File.ReadAllText(FixturePath())).RootElement;

    // Server SDKs send no visitor token: those cases are for browser/mobile SDKs.
    public static IEnumerable<object[]> Names() => new[] { "lookalike", "recommend" }.SelectMany(s =>
        Root.GetProperty(s).GetProperty("cases").EnumerateArray().Where(c => !c.TryGetProperty("visitorToken", out _))
            .Select(c => new object[] { s, c.GetProperty("name").GetString()! }));

    sealed class Edge : HttpMessageHandler
    {
        public readonly List<string> Got = new();
        public string Reply = "{}";
        public int Status = 200;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var b = r.Content == null ? "null" : await r.Content.ReadAsStringAsync(ct);
            Got.Add(Canon(JsonDocument.Parse($"{{\"method\":\"{r.Method}\",\"path\":\"{r.RequestUri!.AbsolutePath}\",\"body\":{b}}}").RootElement));
            return new HttpResponseMessage((System.Net.HttpStatusCode)Status) { Content = new StringContent(Reply, Encoding.UTF8, "application/json") };
        }
    }

    // Key-order independent comparison text.
    static string Canon(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => "{" + string.Join(",", e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => JsonSerializer.Serialize(p.Name) + ":" + Canon(p.Value))) + "}",
        JsonValueKind.Array => "[" + string.Join(",", e.EnumerateArray().Select(Canon)) + "]",
        JsonValueKind.String => JsonSerializer.Serialize(e.GetString()), // the same escaping on both sides
        _ => e.GetRawText(),
    };

    static Dictionary<string, object?>? Map(JsonElement c, string k) =>
        c.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Object
            ? v.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone())
            : null;

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Conformance(string section, string name)
    {
        var c = Root.GetProperty(section).GetProperty("cases").EnumerateArray().First(x => x.GetProperty("name").GetString() == name);
        var edge = new Edge();
        if (c.TryGetProperty("response", out var resp)) edge.Reply = resp.GetRawText();
        if (c.TryGetProperty("status", out var st)) edge.Status = st.GetInt32();
        var cl = new BivrothaClient(new BivrothaOptions { BaseUrl = "http://edge.test", ApiKey = "k", Http = new HttpClient(edge) });
        var call = c.GetProperty("call");
        var op = call.GetProperty("op").GetString();
        Func<Task<JsonElement>> run = op == "lookalike"
            ? () => cl.LookalikeAsync(Map(call, "context"), Map(call, "options"))
            : op == "recommend" ? () => cl.RecommendAsync(extra: Map(call, "body"))
            : () => cl.LookalikeScoreAsync(call.GetProperty("seed").GetString()!, Map(call, "options"));
        if (c.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
        {
            var e = await Assert.ThrowsAsync<ForbiddenException>(run);
            Assert.Equal(err.GetProperty("status").GetInt32(), e.Status);
            Assert.Equal(err.GetProperty("code").GetString(), e.Code);
            Assert.Equal(new[] { Canon(c.GetProperty("request")) }, edge.Got);
            return;
        }
        if (c.TryGetProperty("error", out err) && err.GetBoolean())
        {
            await Assert.ThrowsAsync<ArgumentException>(run);
            Assert.Empty(edge.Got);
            return;
        }
        Assert.Equal(Canon(c.GetProperty("result")), Canon(await run()));
        Assert.Equal(new[] { Canon(c.GetProperty("request")) }, edge.Got);
    }
}
