using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Tests;

namespace Doment.Platform.Linux.Tests;

// The clock's tests measure wall time and CPU time, so they run alone, after the parallel tests.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TimedGroup
{
    public const string Name = "Timed";
}

[Collection(TimedGroup.Name)]
public sealed class PreciseClockContract : MonotonicClockContract
{
    protected override IMonotonicClock CreateClock() => PreciseClock.Instance;
}

[Collection(TimedGroup.Name)]
public sealed class PreciseClockTests
{
    [Fact]
    public void SharesSystemClockScale()
    {
        Assert.Equal(SystemClock.Instance.Frequency, PreciseClock.Instance.Frequency);

        long before = PreciseClock.Instance.Now;
        long system = SystemClock.Instance.Now;
        long after = PreciseClock.Instance.Now;
        Assert.InRange(system, before, after);
    }

    [Fact]
    public void CancelReturnsWithin10Ms()
    {
        PreciseClock clock = PreciseClock.Instance;
        using var stop = new CancellationTokenSource();
        long cancelledAt = 0;
        var canceller = new Thread(() =>
        {
            Thread.Sleep(50);
            cancelledAt = clock.Now;
            stop.Cancel();
        });
        canceller.Start();

        bool reached = clock.WaitUntil(clock.Now + clock.Frequency, stop.Token);
        long returned = clock.Now;
        canceller.Join();

        Assert.False(reached);
        Assert.True(cancelledAt > 0 && returned - cancelledAt <= clock.Frequency / 100, $"{returned - cancelledAt} ticks");
    }

    // The process's CPU time bounds the waiting thread's from above: the test runs alone in its collection.
    [Fact]
    public void a22_ten_thousand_1_ms_waits_overshoot_at_most_200_us_at_p99_and_use_under_5_percent_of_a_core()
    {
        PreciseClock clock = PreciseClock.Instance;
        long millisecond = clock.Frequency / 1000;
        long[] overshoot = new long[10_000];

        TimeSpan cpuBefore = Environment.CpuUsage.TotalTime;
        long started = clock.Now;
        for (int i = 0; i < overshoot.Length; i++)
        {
            long target = clock.Now + millisecond;
            Assert.True(clock.WaitUntil(target, CancellationToken.None));
            overshoot[i] = clock.Now - target;
        }
        double wallMs = (clock.Now - started) * 1000.0 / clock.Frequency;
        double cpuMs = (Environment.CpuUsage.TotalTime - cpuBefore).TotalMilliseconds;

        Array.Sort(overshoot);
        double p99Us = overshoot[9899] * 1_000_000.0 / clock.Frequency;
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"p99 overshoot {p99Us:F1} us, most {overshoot[^1] * 1_000_000.0 / clock.Frequency:F1} us; "
                + $"{cpuMs:F1} ms CPU in {wallMs:F1} ms"
        );
        Assert.True(overshoot[0] >= 0, $"a wait returned {-overshoot[0]} ticks early");
        Assert.True(p99Us <= 200, $"p99 overshoot {p99Us:F1} us exceeds 200 us");
        Assert.True(cpuMs < 0.05 * wallMs, $"{cpuMs:F1} ms CPU in {wallMs:F1} ms is 5% of a core or more");
    }
}
