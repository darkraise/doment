using Doment.Core.Transport.Pacing;

namespace Doment.Core.Tests;

public sealed class PacerTests
{
    private const long Frequency = 1_000_000_000;
    private const long Ms = Frequency / 1000;

    [Fact]
    public void BudgetPerMillisecond()
    {
        const long Target = 20_000 * 1000 / 8;
        var pacer = new Pacer(Frequency);
        pacer.SetRate(Target);

        List<long> sends = SendFor(pacer, 1200, 0, Frequency, int.MaxValue, out bool refillsOnBoundaries);

        Assert.True(refillsOnBoundaries);
        int limit = (int)Math.Ceiling(1.5 * Target * 0.001 / 1200) + 1;
        Assert.Equal(5, limit);
        Assert.InRange(MaxInWindow(sends, Ms), 1, limit);
        Assert.InRange(sends.Count * 1200.0, 1.5 * Target * 0.99, 1.5 * Target * 1.01);
    }

    [Fact]
    public void OpeningFrameSpansItsInterval()
    {
        const long Target = 20_000 * 1000 / 8;
        const int FrameBytes = 400_000;
        long interval = Frequency / 120;
        var pacer = new Pacer(Frequency);
        pacer.SetRate(Target);

        pacer.OpeningFrame(FrameBytes, interval, 0);
        List<long> opening = SendFor(pacer, 1200, 0, Frequency, FrameBytes / 1200 + 1, out _);

        Assert.Equal(FrameBytes / 1200 + 1, opening.Count);
        Assert.InRange(opening[^1] - opening[0], interval - Ms, interval + Ms);

        long start = opening[^1] + Ms;
        List<long> later = SendFor(pacer, 1200, start, start + Frequency, int.MaxValue, out _);
        Assert.InRange(MaxInWindow(later, Ms), 1, 5);
        Assert.InRange(later.Count * 1200.0, 1.5 * Target * 0.99, 1.5 * Target * 1.01);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(10_416, 0)]
    [InlineData(10_417, 0)]
    [InlineData(31_250, 2)]
    [InlineData(52_084, 4)]
    public void SkipCounts(int backlog, int skip)
    {
        const long Target = 10_000 * 1000 / 8;
        long interval = Frequency / 120;
        var test = new SkipTest(Frequency);
        test.SetTarget(Target, 0);

        test.Admit(backlog, 0);

        Assert.Equal(skip, test.SkipFor(interval, 0));
    }

    [Fact]
    public void BacklogDrainsAndExcludes()
    {
        const long Target = 10_000 * 1000 / 8;
        long interval = Frequency / 120;
        var test = new SkipTest(Frequency);
        test.SetTarget(Target, 0);

        // 52,084 bytes less 10 ms at 1,250,000 B/s is 39,584: 3 whole intervals, skip 2.
        test.Admit(52_084, 0);
        Assert.Equal(2, test.SkipFor(interval, 10 * Ms));
        // Drained after a second, and never below zero: the idle time earns no credit.
        Assert.Equal(0, test.SkipFor(interval, Frequency));
        test.Admit(31_250, Frequency);
        Assert.Equal(2, test.SkipFor(interval, Frequency));

        // A new target re-bases the backlog at its own rate from then on.
        test.SetTarget(Target * 2, Frequency);
        Assert.Equal(0, test.SkipFor(interval, Frequency + 10 * Ms));

        test.Exclude();
        test.Admit(52_084, 3 * Frequency);
        Assert.Equal(0, test.SkipFor(interval, 3 * Frequency));
        test.Admit(52_084, 3 * Frequency);
        Assert.Equal(1, test.SkipFor(interval, 3 * Frequency));
    }

    private static List<long> SendFor(Pacer pacer, int bytes, long from, long until, int count, out bool refillsOnBoundaries)
    {
        var sends = new List<long>();
        refillsOnBoundaries = true;
        long now = from;
        while (now < until && sends.Count < count)
        {
            if (pacer.CanSend(bytes, now, out long notBefore))
            {
                pacer.Sent(bytes, now);
                sends.Add(now);
                continue;
            }
            refillsOnBoundaries &= notBefore > now && notBefore % Ms == 0 && notBefore - now <= Ms;
            now = notBefore;
        }
        return sends;
    }

    private static int MaxInWindow(List<long> sends, long window)
    {
        int max = 0;
        int first = 0;
        for (int last = 0; last < sends.Count; last++)
        {
            while (sends[last] - sends[first] >= window)
            {
                first++;
            }
            max = Math.Max(max, last - first + 1);
        }
        return max;
    }
}
