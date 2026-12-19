using System.Collections.Generic;
using Bivrotha;
using Xunit;

public class ErrorTests
{
    [Fact]
    public void ParsesApiErrorShape()
    {
        var e = new BivrothaException(400, "{\"error\":\"invalid_request\",\"message\":\"bad\"," +
            "\"fields\":[{\"path\":\"x\",\"rule\":\"r\"}],\"requestId\":\"rq\",\"docs\":\"https://d\"}");
        Assert.Equal("invalid_request", e.Code);
        Assert.Equal("rq", e.RequestId);
        Assert.Equal("https://d", e.Docs);
        Assert.Equal("x", Assert.Single(e.Fields).Path);
        Assert.Contains("bad", e.Message);
        Assert.False(e.Retryable);
    }

    [Fact]
    public void EraseRateLimitedIsNotRetryableAndCarriesRetryAfter()
    {
        var e = BivrothaException.From(429, "{\"error\":\"erase_rate_limited\"}", 1800);
        Assert.Equal("erase_rate_limited", e.Code);
        Assert.Equal(1800, e.RetryAfter);
        Assert.False(e.Retryable);
        Assert.True(BivrothaException.From(429, "{}", 5).Retryable);
    }

    [Fact]
    public void NonJsonBody()
    {
        var e = new BivrothaException(503, "down");
        Assert.Equal("http_503", e.Code);
        Assert.True(e.Retryable);
    }

    [Fact]
    public void RecommendBodyMergesExtraFields()
    {
        var b = BivrothaClient.RecommendBody(null, "shop", "s1", 4, null,
            new Dictionary<string, object?> { ["strategy"] = "similar", ["itemId"] = "a", ["rules"] = null });
        Assert.Equal(new[] { "strategy", "itemId", "catalog", "subject", "limit" }, b.Keys);
    }
}
