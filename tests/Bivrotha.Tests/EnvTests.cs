using System.Collections.Generic;
using Bivrotha;
using Xunit;

public class EnvTests
{
    static System.Func<string, string?> From(Dictionary<string, string> d) =>
        k => d.TryGetValue(k, out var v) ? v : null;

    [Fact]
    public void NewNamesWinOverNet()
    {
        Assert.Equal("old", BivrothaClient.EnvDefault("ORG", From(new() { ["NET_ORG"] = "old" })));
        Assert.Equal("new", BivrothaClient.EnvDefault("ORG",
            From(new() { ["NET_ORG"] = "old", ["BIVROTHA_ORG"] = "new" })));
        Assert.Equal("legacy", BivrothaClient.EnvDefault("TOKEN",
            From(new() { ["NET_API_TOKEN"] = "legacy" })));
        Assert.Null(BivrothaClient.EnvDefault("ORG", From(new() { ["BIVROTHA_ORG"] = "" })));
    }
}
