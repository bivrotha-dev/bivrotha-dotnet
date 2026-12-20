using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Bivrotha;
using Xunit;

// Event ids from facts (EV-18), trace context (DX-107), receipts, wait=processed, batch defaults and alias batch.
public class WriteTests
{
    static string FixturePath([System.Runtime.CompilerServices.CallerFilePath] string here = "")
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "../.."));
        var mirror = Path.Combine(root, "testdata/conformance.json");
        return File.Exists(mirror) ? mirror : Path.Combine(root, "../conformance.json");
    }

    static JsonElement Section(string name) =>
        JsonDocument.Parse(File.ReadAllText(FixturePath())).RootElement.GetProperty(name).GetProperty("cases").Clone();

    static string? Str(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // Compact text of a value, so a pretty-printed fixture compares with the client's output.
    static string Norm(JsonElement e) => JsonSerializer.Serialize(e);

    static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();

    // Answers the queued (status, body) pairs in order and records method, path+query and body.
    sealed class Fake : HttpMessageHandler
    {
        public readonly List<(string Method, string Url, JsonElement Body)> Got = new();
        public readonly Queue<(int Status, string Body)> Replies = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var b = r.Content == null ? "" : await r.Content.ReadAsStringAsync(ct);
            Got.Add((r.Method.Method, r.RequestUri!.PathAndQuery, b == "" ? default : Json(b)));
            var (status, body) = Replies.Count > 0 ? Replies.Dequeue() : (202, "{}");
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) };
        }
    }

    static (BivrothaClient, Fake) Client(string[]? consent = null, Func<string?>? trace = null)
    {
        var fake = new Fake();
        var cl = new BivrothaClient(new BivrothaOptions
        {
            BaseUrl = "http://edge.test", ApiKey = "k", Http = new HttpClient(fake),
            Sleep = (_, _) => Task.CompletedTask, Traceparent = trace,
        });
        cl.SetConsent(consent ?? new[] { "analytics" });
        return (cl, fake);
    }

    static readonly Subject U1 = new() { AccountId = "u_1" };

    [Fact]
    public async Task SetSizesSendsEntriesWithoutUnsetKeys()
    {
        var (cl, fake) = Client(new[] { "personalization" });
        Assert.True(await cl.SetSizesAsync(new[]
        {
            new SizeEntry { Domain = "shoes", Value = "10.5", System = "us", Scale = "mens" },
            new SizeEntry { Domain = "tops", Value = "M" },
        }, "u_1"));
        var (method, url, body) = fake.Got.Last();
        Assert.Equal("PUT", method);
        Assert.EndsWith("/preferences", url.Split('?')[0]);
        Assert.Equal(
            Json("{\"values\":{\"sizes\":[{\"domain\":\"shoes\",\"value\":\"10.5\",\"system\":\"us\",\"scale\":\"mens\"},{\"domain\":\"tops\",\"value\":\"M\"}]}}").ToString(),
            body.ToString());
    }

    public static IEnumerable<object[]> EventIdNames() => Section("eventIdFrom").EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });
    public static IEnumerable<object[]> TraceNames() => Section("trace").EnumerateArray()
        .Where(c => !c.TryGetProperty("sdks", out var s) || s.EnumerateArray().Any(x => x.GetString() == "dotnet"))
        .Select(c => new object[] { c.GetProperty("name").GetString()! });
    public static IEnumerable<object[]> AliasNames() => Section("alias").EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });

    [Theory]
    [MemberData(nameof(EventIdNames))]
    public void EventIdFromMatchesTheVectors(string name)
    {
        var c = Section("eventIdFrom").EnumerateArray().First(x => x.GetProperty("name").GetString() == name);
        var parts = c.GetProperty("parts").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(c.GetProperty("expected").GetString(), BivrothaClient.EventIdFrom(c.GetProperty("namespace").GetString()!, parts));
    }

    [Fact]
    public void EventIdFromNeedsANamespace() =>
        Assert.Throws<ArgumentException>(() => BivrothaClient.EventIdFrom("", "a"));

    [Theory]
    [MemberData(nameof(TraceNames))]
    public async Task TraceparentOnTheEvent(string name)
    {
        var c = Section("trace").EnumerateArray().First(x => x.GetProperty("name").GetString() == name);
        var header = Str(c, "requestHeader");
        var (cl, fake) = Client(trace: () => header);
        await cl.TrackAsync(new Event { Name = "e", Subject = U1, Traceparent = Str(c, "traceparent") });
        var sent = Assert.Single(fake.Got).Body;
        Assert.Equal(Str(c.GetProperty("expect"), "traceparent"), Str(sent, "traceparent"));
        Assert.Equal("e", Str(sent, "eventName")); // an invalid value never stops the event
    }

    [Fact]
    public async Task AThrowingTraceparentOptionSendsNone()
    {
        var (cl, fake) = Client(trace: () => throw new InvalidOperationException());
        await cl.TrackAsync(new Event { Name = "e", Subject = U1 });
        Assert.False(fake.Got[0].Body.TryGetProperty("traceparent", out _));
    }

    [Fact]
    public void ValidTraceparentRejectsATrailingNewline() =>
        Assert.Null(BivrothaClient.ValidTraceparent("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01\n"));

    [Theory]
    [MemberData(nameof(AliasNames))]
    public async Task Alias(string name)
    {
        var c = Section("alias").EnumerateArray().First(x => x.GetProperty("name").GetString() == name);
        var (cl, fake) = Client(c.GetProperty("consent").EnumerateArray().Select(x => x.GetString()!).ToArray());
        foreach (var ex in c.GetProperty("exchanges").EnumerateArray())
            fake.Replies.Enqueue((ex.GetProperty("status").GetInt32(), ex.GetProperty("response").GetRawText()));
        var call = c.GetProperty("call");
        object? result = null;
        BivrothaException? err = null;
        try
        {
            if (Str(call, "op") == "alias") result = await cl.AliasAsync(Str(call, "anonymousId")!, Str(call, "accountId")!);
            else
                result = await cl.AliasBatchAsync(call.GetProperty("pairs").EnumerateArray().Select(p =>
                    new AliasPair { AnonymousId = Str(p, "anonymousId")!, AccountId = Str(p, "accountId")!, ObservedAt = Str(p, "observedAt") }),
                    call.TryGetProperty("dryRun", out var d) && d.GetBoolean());
        }
        catch (BivrothaException e) { err = e; }

        var exchanges = c.GetProperty("exchanges").EnumerateArray().ToList();
        Assert.Equal(exchanges.Count, fake.Got.Count);
        for (var i = 0; i < exchanges.Count; i++)
        {
            var req = exchanges[i].GetProperty("request");
            Assert.Equal(req.GetProperty("path").GetString(), fake.Got[i].Url);
            Assert.Equal(Norm(req.GetProperty("body")), Norm(fake.Got[i].Body));
        }
        if (c.TryGetProperty("error", out var want))
        {
            Assert.NotNull(err);
            Assert.Equal(want.GetProperty("status").GetInt32(), err!.Status);
            Assert.Equal(want.GetProperty("code").GetString(), err.Code);
            Assert.Equal(Norm(want.GetProperty("details")), Norm(Json(err.Body).GetProperty("details")));
        }
        else if (result is AliasBatchResult b)
        {
            var w = c.GetProperty("result");
            Assert.Equal(w.GetProperty("results").GetArrayLength(), b.Results.Count);
            Assert.Equal(w.GetProperty("dryRun").GetBoolean(), b.DryRun);
            foreach (var (row, i) in b.Results.Select((r, i) => (r, i)))
            {
                var wr = w.GetProperty("results")[i];
                Assert.Equal(wr.GetProperty("index").GetInt32(), row.Index);
                Assert.Equal(wr.GetProperty("status").GetString(), row.Status);
                Assert.Equal(Str(wr, "profileId"), row.ProfileId);
                Assert.Equal(wr.TryGetProperty("error", out var we) ? Norm(we.GetProperty("details")) : null, row.Error?.Details is { } dt ? Norm(dt) : null);
            }
            foreach (var k in w.GetProperty("counts").EnumerateObject()) Assert.Equal(k.Value.GetInt32(), b.Counts[k.Name]);
        }
        else if (c.GetProperty("result").ValueKind == JsonValueKind.Null) Assert.Null(result);
        else Assert.Equal(Norm(c.GetProperty("result")), Norm((JsonElement)result!));
    }

    [Fact]
    public async Task AliasBatchChunksAndNumbersRowsOverTheWholeList()
    {
        var (cl, fake) = Client(new[] { "personalization" });
        fake.Replies.Enqueue((200, "{\"results\":[{\"index\":0,\"status\":\"linked\"},{\"index\":999,\"status\":\"noop\"}],\"counts\":{\"linked\":1,\"noop\":1}}"));
        fake.Replies.Enqueue((200, "{\"results\":[{\"index\":0,\"status\":\"merged\",\"eventsMoved\":4}],\"counts\":{\"merged\":1}}"));
        var pairs = Enumerable.Range(0, 1001).Select(i => new AliasPair { AnonymousId = "a" + i, AccountId = "u" + i });
        var r = (await cl.AliasBatchAsync(pairs))!;
        Assert.Equal(2, fake.Got.Count);
        Assert.Equal(1000, fake.Got[0].Body.GetProperty("pairs").GetArrayLength());
        Assert.Equal(1, fake.Got[1].Body.GetProperty("pairs").GetArrayLength());
        Assert.Equal(new[] { 0, 999, 1000 }, r.Results.Select(x => x.Index));
        Assert.Equal(4, r.Results[2].EventsMoved);
        Assert.Equal(1, r.Counts["merged"]);
        Assert.Equal(1, r.Counts["linked"]);
        Assert.Equal(0, r.Counts["frozen"]);
        Assert.False(r.DryRun);
    }

    [Fact]
    public async Task WaitProcessedSendsTheQueryAndResolvesTheFate()
    {
        var (cl, fake) = Client();
        fake.Replies.Enqueue((200, "{\"accepted\":1,\"events\":[{\"index\":0,\"status\":\"accepted\",\"id\":\"e1\",\"fate\":{\"status\":\"processed\"}}],\"wait\":{\"reached\":true,\"waitedMs\":120}}"));
        var w = (await cl.TrackAsync(new Event { Name = "order_completed", Subject = U1 }, BivrothaClient.WaitProcessed(3000)))!;
        Assert.Equal("/v1/events?wait=processed&timeoutMs=3000", fake.Got[0].Url);
        Assert.True(w.Reached);
        Assert.Equal(120, w.WaitedMs);
        Assert.Equal("processed", w.Fate!.Value.GetProperty("status").GetString());
        Assert.Equal(1, w.Receipts.Accepted);
    }

    [Fact]
    public async Task AWaitThatRunsOutResolvesNotReachedWithTheQueuedFate()
    {
        var (cl, fake) = Client();
        fake.Replies.Enqueue((200, "{\"accepted\":1,\"events\":[{\"index\":0,\"status\":\"accepted\",\"fate\":{\"status\":\"queued\"}}],\"wait\":{\"reached\":false,\"waitedMs\":2000}}"));
        var w = (await cl.TrackAsync(new Event { Name = "e", Subject = U1 }, BivrothaClient.WaitProcessed()))!;
        Assert.Equal("/v1/events?wait=processed", fake.Got[0].Url);
        Assert.False(w.Reached);
        Assert.Equal(2000, w.WaitedMs);
        Assert.Equal("queued", w.Fate!.Value.GetProperty("status").GetString());
    }

    [Fact]
    public async Task WaitWithoutConsentSendsNothing()
    {
        var (cl, fake) = Client(new[] { "analytics" });
        Assert.Null(await cl.TrackAsync(new Event { Name = "e", Purpose = "advertising" }, BivrothaClient.WaitProcessed()));
        Assert.Empty(fake.Got);
    }

    [Fact]
    public async Task BatchDefaultsAreSentOnceAtTheTop()
    {
        var (cl, fake) = Client();
        var r = await cl.BatchAsync(new[] { new Event { Name = "a", Subject = U1 } }, new BatchOptions
        {
            Atomic = true,
            Defaults = new BatchDefaults
            {
                Context = new Dictionary<string, object?> { ["locale"] = "en-GB" }, ConsentRef = "c1",
                Subject = new Subject { AccountId = "u_9" }, Purposes = new[] { "analytics" },
            },
        });
        Assert.Equal("/v1/batch?atomic=1", fake.Got[0].Url);
        Assert.Equal("{\"subject\":{\"accountId\":\"u_9\"},\"purposes\":[\"PURPOSE_ANALYTICS\"],\"context\":{\"locale\":\"en-GB\"},\"consentRef\":\"c1\"}",
            Norm(fake.Got[0].Body.GetProperty("defaults")));
        Assert.NotNull(r);
    }

    [Fact]
    public async Task ABatchWithNoConsentedEventSendsNothing()
    {
        var (cl, fake) = Client();
        Assert.Null(await cl.BatchAsync(new[] { new Event { Name = "a", Purpose = "advertising" } }, new BatchOptions()));
        Assert.Empty(fake.Got);
    }

    [Fact]
    public async Task BatchReceiptsCarryReplayedMismatchesAndDuplicateDetails()
    {
        var (cl, fake) = Client();
        fake.Replies.Enqueue((202, "{\"accepted\":0,\"duplicate\":2,\"replayed\":true,\"payloadMismatches\":1,\"policyVersion\":7,\"requestId\":\"req_1\"," +
            "\"events\":[{\"index\":0,\"status\":\"duplicate\",\"duplicateOf\":\"e0\",\"firstReceivedAt\":\"2026-01-02T03:04:05Z\",\"payloadMatches\":true}," +
            "{\"index\":1,\"status\":\"duplicate\",\"reason\":\"dedupe_key\",\"duplicateOf\":\"e9\",\"payloadMatches\":false}]}"));
        var r = (await cl.BatchAsync(new[] { new Event { Name = "a", Subject = U1 }, new Event { Name = "b", Subject = U1 } }, new BatchOptions()))!;
        Assert.True(r.Replayed);
        Assert.Equal(1, r.PayloadMismatches);
        Assert.Equal(2, r.Duplicate);
        Assert.Equal(7, r.PolicyVersion);
        Assert.Equal("req_1", r.RequestId);
        Assert.Equal("e0", r.Events[0].DuplicateOf);
        Assert.Equal("2026-01-02T03:04:05Z", r.Events[0].FirstReceivedAt);
        Assert.True(r.Events[0].PayloadMatches);
        Assert.False(r.Events[1].PayloadMatches);
        Assert.Equal("dedupe_key", r.Events[1].Reason);
    }

    [Fact]
    public async Task ImportAddsUpChunksAndDerivesStableIds()
    {
        var (cl, fake) = Client();
        var at = new DateTimeOffset(2025, 3, 1, 10, 0, 0, TimeSpan.Zero);
        var rows = new[]
        {
            new ImportEvent { Name = "a", OccurredAt = at, Subject = U1, Props = new Dictionary<string, object?> { ["b"] = 1, ["a"] = 2 } },
            new ImportEvent { Name = "kept", OccurredAt = at, Subject = U1, EventId = "own-id" },
            new ImportEvent { Name = "skipped", OccurredAt = at, Purpose = "advertising" },
        };
        fake.Replies.Enqueue((202, "{\"accepted\":0,\"duplicate\":2,\"replayed\":true,\"payloadMismatches\":1}"));
        var r = await cl.ImportAsync(rows, new BatchOptions { Effects = "all" });
        Assert.Equal("/v1/import?effects=all", fake.Got[0].Url);
        Assert.Equal(2, r.Duplicate);
        Assert.Equal(1, r.Skipped);
        Assert.True(r.Replayed);
        Assert.Equal(1, r.PayloadMismatches);
        var ev = fake.Got[0].Body.GetProperty("events");
        Assert.Equal(2, ev.GetArrayLength());
        Assert.Equal("2025-03-01T10:00:00.000Z", Str(ev[0], "occurredAt"));
        Assert.Equal("own-id", Str(ev[1], "eventId"));
        // keys are sorted before hashing, so prop order does not change the id
        Assert.Equal(BivrothaClient.EventIdFrom("bivrotha.import", "a", "2025-03-01T10:00:00.000Z", "{\"accountId\":\"u_1\"}", "{\"a\":2,\"b\":1}"), Str(ev[0], "eventId"));
    }

    [Fact]
    public async Task ImportOfNothingIsNotReplayed()
    {
        var (cl, fake) = Client();
        var r = await cl.ImportAsync(new ImportEvent[0]);
        Assert.False(r.Replayed);
        Assert.Empty(fake.Got);
    }
}
