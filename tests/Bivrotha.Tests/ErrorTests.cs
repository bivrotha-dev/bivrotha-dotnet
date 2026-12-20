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
    public void RetryableAndRetryAfterComeFromTheBody()
    {
        var limited = new BivrothaException(429, "{\"error\":\"rate_limited\",\"retryable\":true,\"retryAfter\":12}");
        Assert.True(limited.Retryable);
        Assert.Equal(12, limited.RetryAfter);
        Assert.False(new BivrothaException(503, "{\"error\":\"profile_unavailable\",\"retryable\":false}").Retryable);
        Assert.True(new BivrothaException(400, "{\"error\":\"x\",\"retryable\":true}").Retryable);
        var old = new BivrothaException(502, "{\"error\":\"upstream_error\"}");
        Assert.True(old.Retryable);
        Assert.Equal(0, old.RetryAfter);
    }

    [Fact]
    public void RecommendBodyMergesExtraFields()
    {
        var b = BivrothaClient.RecommendBody(null, "shop", "s1", 4, null,
            new Dictionary<string, object?> { ["strategy"] = "similar", ["itemId"] = "a", ["rules"] = null });
        Assert.Equal(new[] { "strategy", "itemId", "catalog", "subject", "limit" }, b.Keys);
    }

    [Fact]
    public void QuotaExceededIsNotRetriedAndExposesTheQuota()
    {
        var e = BivrothaException.From(429, "{\"error\":\"quota_exceeded\",\"meter\":\"accepted_events\"," +
            "\"scope\":\"plan\",\"limit\":100000,\"used\":100000,\"resetsAt\":\"2027-01-01T00:00:00Z\"," +
            "\"upgradeUrl\":\"https://app.bivrotha.com/billing?orgId=o1\",\"retryable\":false,\"retryAfter\":1080000}", 1080000);
        var q = Assert.IsType<QuotaExceededException>(e);
        Assert.Equal("accepted_events", q.Meter);
        Assert.Equal("plan", q.Scope);
        Assert.Equal(100000L, q.Limit);
        Assert.Equal(100000L, q.Used);
        Assert.Equal("2027-01-01T00:00:00Z", q.ResetsAt);
        Assert.Equal("https://app.bivrotha.com/billing?orgId=o1", q.UpgradeUrl);
        Assert.Equal(1080000, q.RetryAfter);
        Assert.False(q.Retryable);
        // an older server's body does not say retryable:false
        Assert.False(BivrothaException.From(429, "{\"error\":\"quota_exceeded\"}", null).Retryable);
        // rate_limited stays retried
        var r = BivrothaException.From(429, "{\"error\":\"rate_limited\"}", null);
        Assert.IsNotType<QuotaExceededException>(r);
        Assert.True(r.Retryable);
    }
}
