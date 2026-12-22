using System.Net;
using Doment.Core.Security;
using Doment.Simulation;

namespace Doment.Core.Tests;

public sealed class RetryTokenTests
{
    [Fact]
    public void Intervals()
    {
        var clock = new ManualClock();
        using var tokens = new RetryTokens(clock);
        SocketAddress from = new IPEndPoint(IPAddress.Parse("192.0.2.7"), 5000).Serialize();
        SocketAddress otherPort = new IPEndPoint(IPAddress.Parse("192.0.2.7"), 5001).Serialize();
        var token = new byte[32];
        tokens.Write(from, token);
        Assert.Contains(token, b => b != 0);

        Assert.True(tokens.Check(from, token));
        Assert.False(tokens.Check(otherPort, token));

        clock.WaitUntil(9 * clock.Frequency, CancellationToken.None);
        Assert.True(tokens.Check(from, token));

        clock.WaitUntil(19 * clock.Frequency, CancellationToken.None);
        Assert.True(tokens.Check(from, token));
        Assert.False(tokens.Check(otherPort, token));

        clock.WaitUntil(20_100_000, CancellationToken.None);
        Assert.False(tokens.Check(from, token));

        using var others = new RetryTokens(clock);
        Assert.False(others.Check(from, token));
        Assert.False(tokens.Check(from, token.AsSpan(0, 31)));
    }

    [Fact]
    public void DisposedTokensThrow()
    {
        var tokens = new RetryTokens(new ManualClock());
        SocketAddress from = new IPEndPoint(IPAddress.Parse("192.0.2.7"), 5000).Serialize();
        var token = new byte[32];
        tokens.Dispose();
        tokens.Dispose();

        Assert.Throws<ObjectDisposedException>(() => tokens.Write(from, token));
        Assert.Throws<ObjectDisposedException>(() => tokens.Check(from, token));
    }
}
