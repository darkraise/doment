namespace Doment.Bench.Tests;

public sealed class FateTests
{
    private static readonly PacketIdentity Pinned = new("client", "p0", "203.0.113.20:4000", 0);

    [Fact]
    public void DrawIsAPureFunction()
    {
        ulong value = Fate.Draw(42, "client/up", Pinned, 0);

        Assert.Equal(value, Fate.Draw(42, "client/up", Pinned, 0));
        Assert.NotEqual(value, Fate.Draw(43, "client/up", Pinned, 0));
        Assert.NotEqual(value, Fate.Draw(42, "client/down", Pinned, 0));
        Assert.NotEqual(value, Fate.Draw(42, "client/up", Pinned with { Node = "other" }, 0));
        Assert.NotEqual(value, Fate.Draw(42, "client/up", Pinned with { SourceName = "p1" }, 0));
        Assert.NotEqual(value, Fate.Draw(42, "client/up", Pinned with { DestinationName = "203.0.113.20:4001" }, 0));
        Assert.NotEqual(value, Fate.Draw(42, "client/up", Pinned with { Sequence = 1 }, 0));
        Assert.NotEqual(value, Fate.Draw(42, "client/up", Pinned, 1));
        Assert.Equal(PinnedValue, value);
    }

    [Fact]
    public void StringBoundariesAreKept()
    {
        Assert.NotEqual(Fate.Draw(42, "q", new("ab", "c", "d", 0), 0), Fate.Draw(42, "q", new("a", "bc", "d", 0), 0));
        Assert.NotEqual(Fate.PortDraw(42, "nat", "ab", 0), Fate.PortDraw(42, "na", "tab", 0));
    }

    [Fact]
    public void PortDrawIsAPureFunction()
    {
        ulong value = Fate.PortDraw(42, "home-nat", "client p0 203.0.113.20", 0);

        Assert.Equal(value, Fate.PortDraw(42, "home-nat", "client p0 203.0.113.20", 0));
        Assert.NotEqual(value, Fate.PortDraw(42, "home-nat", "client p0 203.0.113.20", 1));
        Assert.NotEqual(value, Fate.PortDraw(42, "home-nat", "client p1 203.0.113.20", 0));
    }

    private const ulong PinnedValue = 11658429999094735044;
}
