using Bivrotha;
using Xunit;

public class SseTests
{
    [Fact]
    public void ParsesSplitChunks()
    {
        var p = new Sse();
        Assert.Empty(p.Feed("event: change\nid: 7\nda"));
        var evs = p.Feed("ta: {\"a\":1}\n\n: ping\n\nevent: change\r\ndata: x\r\n\r\n");
        Assert.Equal(2, evs.Count);
        Assert.Equal(("change", "7", "{\"a\":1}"), evs[0]);
        Assert.Equal(("change", "", "x"), evs[1]);
    }
}
