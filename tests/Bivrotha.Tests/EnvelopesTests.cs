using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Bivrotha;
using Xunit;

public class EnvelopesTests
{
    static string FixturePath([System.Runtime.CompilerServices.CallerFilePath] string here = "")
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "../.."));
        var mirror = Path.Combine(root, "testdata/conformance.json");
        return File.Exists(mirror) ? mirror : Path.Combine(root, "../conformance.json");
    }

    static readonly JsonElement Whole = JsonDocument.Parse(File.ReadAllText(FixturePath())).RootElement;

    public static IEnumerable<object[]> BatchCases() =>
        Whole.GetProperty("signedEnvelopeBatch").GetProperty("cases").EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });

    public static IEnumerable<object[]> RotationCases() =>
        Whole.GetProperty("webhookRotation").GetProperty("cases").EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });

    static JsonElement Case(string section, string name) =>
        Whole.GetProperty(section).GetProperty("cases").EnumerateArray().First(c => c.GetProperty("name").GetString() == name);

    sealed class Fake : HttpMessageHandler
    {
        public readonly List<(HttpRequestMessage Req, string Body)> Seen = new();
        readonly int status;
        readonly string answer;
        public Fake(int status, string answer) { this.status = status; this.answer = answer; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Seen.Add((r, r.Content == null ? "" : await r.Content.ReadAsStringAsync()));
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        }
    }

    static SignedEnvelope Env(string id) =>
        new SignedEnvelope { Id = id, Type = "acme.form.submitted", OccurredAt = "2026-12-19T10:00:00Z", Person = new EnvelopePerson { Id = "acc_1" } };

    [Fact]
    public async Task SignsTheRawBodyAndReturnsThePerItemResultsOfABatch()
    {
        var fake = new Fake(202, "{\"accepted\":1,\"results\":[{\"id\":\"a\",\"status\":\"accepted\",\"events\":1},{\"id\":\"b\",\"status\":\"ignored\",\"events\":0}]}");
        var now = DateTimeOffset.FromUnixTimeSeconds(1766138400);
        var got = await Envelopes.SendEnvelopesAsync("http://e/x", "whsec", new[] { Env("a"), Env("b") }, new HttpClient(fake), now);
        Assert.Equal(new[] { "accepted", "ignored" }, got.Select(r => r.Status));
        var (req, body) = fake.Seen[0];
        Assert.Equal(2, JsonDocument.Parse(body).RootElement.GetArrayLength());
        Assert.Equal("application/json", req.Content!.Headers.ContentType!.MediaType);
        Assert.True(Webhook.Verify("whsec", body, req.Headers.GetValues(Webhook.SignatureHeader).Single(), null, now));
    }

    [Fact]
    public async Task OneEnvelopeIsPostedAsAnObjectAndAbsentFieldsAreLeftOut()
    {
        var fake = new Fake(202, "{\"accepted\":1}");
        var got = await Envelopes.SendEnvelopesAsync("http://e/x", "s", new[] { Env("a") }, new HttpClient(fake));
        var sent = JsonDocument.Parse(fake.Seen[0].Body).RootElement;
        Assert.Equal("a", sent.GetProperty("id").GetString());
        Assert.False(sent.TryGetProperty("org", out _));
        Assert.Equal(1, got[0].Events);
    }

    [Fact]
    public async Task RefusesAnEmptyOrOversizedBatchWithoutARequest()
    {
        var fake = new Fake(202, "{}");
        foreach (var batch in new[] { new List<SignedEnvelope>(), Enumerable.Range(0, 101).Select(i => Env(i.ToString())).ToList() })
        {
            var e = await Assert.ThrowsAsync<BivrothaException>(() => Envelopes.SendEnvelopesAsync("http://e/x", "s", batch, new HttpClient(fake)));
            Assert.Equal("too_many", e.Code);
        }
        Assert.Empty(fake.Seen);
    }

    [Theory]
    [MemberData(nameof(BatchCases))]
    public async Task SignedEnvelopeBatchConformance(string name)
    {
        var c = Case("signedEnvelopeBatch", name);
        var status = c.TryGetProperty("status", out var s) ? s.GetInt32() : 202;
        var fake = new Fake(status, c.TryGetProperty("answer", out var a) ? a.GetRawText() : "{}");
        var sent = Enumerable.Range(1, c.GetProperty("envelopes").GetInt32()).Select(i => Env("e" + i)).ToList();
        if (c.TryGetProperty("error", out var err))
        {
            var e = await Assert.ThrowsAsync<BivrothaException>(() => Envelopes.SendEnvelopesAsync("http://e/x", "s", sent, new HttpClient(fake)));
            Assert.Equal(err.GetString(), e.Code);
        }
        else
        {
            var got = await Envelopes.SendEnvelopesAsync("http://e/x", "s", sent, new HttpClient(fake));
            var want = c.GetProperty("returns").EnumerateArray().ToList();
            Assert.Equal(want.Count, got.Count);
            for (var i = 0; i < want.Count; i++)
            {
                string? W(string k) => want[i].TryGetProperty(k, out var v) ? v.GetString() : null;
                Assert.Equal(W("id"), got[i].Id);
                Assert.Equal(W("status"), got[i].Status);
                Assert.Equal(want[i].GetProperty("events").GetInt32(), got[i].Events);
                Assert.Equal(W("error"), got[i].Error);
                Assert.Equal(W("lane"), got[i].Lane);
                Assert.Equal(W("reason"), got[i].Reason);
            }
        }
        if (c.TryGetProperty("request", out var rq) && rq.ValueKind == JsonValueKind.Null) Assert.Empty(fake.Seen);
    }

    [Theory]
    [MemberData(nameof(RotationCases))]
    public void WebhookRotationVectors(string name)
    {
        var c = Case("webhookRotation", name);
        Assert.Equal(c.GetProperty("expect").GetBoolean(), Webhook.Verify(c.GetProperty("secret").GetString()!, c.GetProperty("body").GetString()!,
            c.GetProperty("header").GetString(), null, DateTimeOffset.FromUnixTimeSeconds(c.GetProperty("now").GetInt64())));
    }

    public static IEnumerable<object[]> WebhookCases() =>
        Whole.GetProperty("webhooks").GetProperty("cases").EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });

    [Theory]
    [MemberData(nameof(WebhookCases))]
    public void ConstructEventRunsTheSharedWebhookCases(string name)
    {
        var c = Case("webhooks", name);
        string secret = c.GetProperty("secret").GetString()!, body = c.GetProperty("body").GetString()!;
        var now = c.GetProperty("now").GetInt64();
        var t = now + (c.TryGetProperty("skew", out var sk) ? sk.GetInt64() : 0);
        string? sig = c.GetProperty("signature").GetString() switch
        {
            "v1" => Webhook.Sign(secret, body, t),
            "v1_overlap" => Webhook.Sign("another", body, t) + ",v1=" + Webhook.Sign(secret, body, t).Split(new[] { ",v1=" }, StringSplitOptions.None)[1],
            "bad" => Webhook.Sign("another", body, t),
            "sha256" => "sha256=" + string.Concat(new System.Security.Cryptography.HMACSHA256(Encoding.UTF8.GetBytes(secret)).ComputeHash(Encoding.UTF8.GetBytes(body)).Select(b => b.ToString("x2"))),
            _ => null,
        };
        var bare = c.TryGetProperty("bare", out var b0) && b0.GetBoolean();
        var headers = bare ? new Dictionary<string, string>() : c.GetProperty("headers").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);
        var seen = c.TryGetProperty("tamper", out var tm) && tm.GetBoolean() ? body + " " : body;
        var strict = c.TryGetProperty("strict", out var st) && st.GetBoolean();
        var expect = c.GetProperty("expect");
        Func<WebhookEvent> build = () => Webhook.ConstructEvent(secret, seen, headers, sig, bare ? c.GetProperty("event").GetString() : null, null, strict, null, DateTimeOffset.FromUnixTimeSeconds(now));
        if (expect.TryGetProperty("error", out var err))
            Assert.Equal(err.GetString(), Assert.Throws<BivrothaException>(build).Code);
        else
        {
            var ev = build();
            Assert.Equal(expect.GetProperty("type").GetString(), ev.Type);
            Assert.Equal(expect.GetProperty("family").GetString(), ev.Family);
            Assert.Equal(expect.GetProperty("deliveryId").GetString(), ev.DeliveryId);
        }
    }

    [Fact]
    public void SignReproducesAVectorSignature()
    {
        var c = Whole.GetProperty("webhookRotation").GetProperty("cases")[0];
        var v1 = System.Text.RegularExpressions.Regex.Match(c.GetProperty("header").GetString()!, "v1=([0-9a-f]+)").Groups[1].Value;
        Assert.Equal($"t=1797681600,v1={v1}", Webhook.Sign("whsec_new", c.GetProperty("body").GetString()!, 1797681600));
    }

    [Fact]
    public void VerifyRejectsAStaleTamperedOrMissingHeader()
    {
        DateTimeOffset At(long t) => DateTimeOffset.FromUnixTimeSeconds(t);
        var h = Webhook.Sign("s", "{}", 1000);
        Assert.True(Webhook.Verify("s", "{}", h, null, At(1000)));
        Assert.False(Webhook.Verify("s", "{}", h, null, At(1301)));
        Assert.True(Webhook.Verify("s", "{}", h, TimeSpan.FromSeconds(400), At(1301)));
        Assert.False(Webhook.Verify("s", "{ }", h, null, At(1000)));
        Assert.False(Webhook.Verify("s", "{}", null, null, At(1000)));
        Assert.False(Webhook.Verify("s", "{}", "t=1000", null, At(1000)));
    }
}
