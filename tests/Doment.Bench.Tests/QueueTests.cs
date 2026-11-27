namespace Doment.Bench.Tests;

public sealed class QueueTests
{
    [Fact]
    public void LossMatchesPercentAndSeed()
    {
        var lost42 = LostSequences(42);

        Assert.InRange(lost42.Count, 900, 1100);
        Assert.Equal(lost42, LostSequences(42));
        Assert.NotEqual(lost42, LostSequences(43));
    }

    [Fact]
    public void DelayWithinJitterBounds()
    {
        var queue = new BenchQueue("client/up", new QueueProfile(40, 10, 0, null, 65536), 42);
        var delays = new HashSet<long>();

        for (int i = 0; i < 1000; i++)
        {
            long now = 1_000_000 + i;
            var scheduled = Assert.IsType<QueueOutcome.Scheduled>(queue.Offer(Identity(i), 100, now));
            Assert.InRange(scheduled.DelayUs, 30_000, 50_000);
            Assert.Equal(now + scheduled.DelayUs, scheduled.ReleaseUs);
            delays.Add(scheduled.DelayUs);
        }

        Assert.True(delays.Count > 500, $"only {delays.Count} distinct delays");
    }

    [Fact]
    public void RateLimitSerialisesAndOverflows()
    {
        var queue = new BenchQueue("client/up", new QueueProfile(0, 0, 0, 10000, 65536), 42);
        var scheduled = new List<QueueOutcome.Scheduled>();
        int overflowed = 0;

        for (int i = 0; i < 2000; i++)
        {
            switch (queue.Offer(Identity(i), 1250, 500L * i))
            {
                case QueueOutcome.Scheduled s:
                    scheduled.Add(s);
                    break;
                case QueueOutcome.Overflowed:
                    overflowed++;
                    break;
                default:
                    Assert.Fail("a packet was lost by a queue without loss");
                    break;
            }
        }

        Assert.Equal(1051, scheduled.Count);
        Assert.Equal(949, overflowed);
        for (int k = 0; k < scheduled.Count; k++)
        {
            Assert.Equal(new QueueOutcome.Scheduled(1000L * (k + 1), 0), scheduled[k]);
        }
    }

    private static List<long> LostSequences(ulong seed)
    {
        var queue = new BenchQueue("client/up", new QueueProfile(0, 0, 5, null, 65536), seed);
        var lost = new List<long>();
        for (int i = 0; i < 20_000; i++)
        {
            if (queue.Offer(Identity(i), 100, 0) is QueueOutcome.Lost)
            {
                lost.Add(i);
            }
        }
        return lost;
    }

    private static PacketIdentity Identity(long sequence) => new("client", "p0", "203.0.113.20:4000", sequence);
}
