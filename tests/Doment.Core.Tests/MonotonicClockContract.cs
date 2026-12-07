using Doment.Core.Seams;

namespace Doment.Core.Tests;

// Every monotonic clock's contract; ManualClock and PreciseClock derive from it.
public abstract class MonotonicClockContract
{
    protected abstract IMonotonicClock CreateClock();

    [Fact]
    public void WaitReachesTarget()
    {
        IMonotonicClock clock = CreateClock();
        long target = clock.Now + clock.Frequency / 100;

        Assert.True(clock.WaitUntil(target, CancellationToken.None));
        long reached = clock.Now;
        Assert.True(reached >= target, $"returned {target - reached} ticks before the target");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.False(clock.WaitUntil(clock.Now + clock.Frequency, cancelled.Token));
    }
}
