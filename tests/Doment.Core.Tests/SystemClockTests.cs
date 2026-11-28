using System.Diagnostics;

namespace Doment.Core.Tests;

public sealed class SystemClockTests
{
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
