using System.Diagnostics;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Tests;

namespace Doment.Simulation.Tests;

public sealed class ManualClockContract : MonotonicClockContract
{
    protected override IMonotonicClock CreateClock() => new ManualClock();
}

public sealed class ClockTests
{
    [Fact]
    public void ManualClockJumps()
    {
        var clock = new ManualClock();
        var watch = Stopwatch.StartNew();

        bool reached = clock.WaitUntil(5_000_000, CancellationToken.None);

        Assert.True(reached);
        Assert.Equal(5_000_000, clock.Now);
        Assert.True(watch.ElapsedMilliseconds < 100, $"took {watch.ElapsedMilliseconds} ms");
        Assert.Equal(1_000_000, clock.Frequency);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.False(clock.WaitUntil(9_000_000, cancelled.Token));
        Assert.Equal(5_000_000, clock.Now);
    }
}
