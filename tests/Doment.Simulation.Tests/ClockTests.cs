using System.Diagnostics;
using Doment.Core;

namespace Doment.Simulation.Tests;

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

    [Fact]
    public void SystemClockWaitsAndCancels()
    {
        var clock = SystemClock.Instance;
        Assert.Equal(Stopwatch.Frequency, clock.Frequency);
        long start = clock.Now;

        bool reached = clock.WaitUntil(start + (clock.Frequency / 20), CancellationToken.None);

        Assert.True(reached);
        Assert.True(clock.Now - start >= clock.Frequency / 20);

        using var stop = new CancellationTokenSource();
        var canceller = new Thread(() =>
        {
            Thread.Sleep(50);
            stop.Cancel();
        });
        var watch = Stopwatch.StartNew();
        canceller.Start();

        bool waited = clock.WaitUntil(clock.Now + (clock.Frequency * 5), stop.Token);

        long elapsed = watch.ElapsedMilliseconds;
        canceller.Join();
        Assert.False(waited);
        Assert.True(elapsed < 500, $"cancel took {elapsed} ms");
    }
}
