using Doment.Core.Timing;

namespace Doment.Core.Tests;

public sealed class ClockOffsetEstimatorTests
{
    private const long Offset = 7_000_000_000;
    private const long Ms = 1_000_000;
    private const long Start = 50_000_000_000;

    // A probe sent at client instant t1 that takes `up` to the host and `down` back, the host answering at once.
    private static void Probe(ClockOffsetEstimator estimator, long t1, long up, long down, long offset = Offset)
    {
        long t2 = t1 + up + offset;
        estimator.Add(t1, t2, t2, t1 + up + down);
    }

    [Theory]
    [InlineData("symmetric")]
    [InlineData("asymmetric")]
    [InlineData("lowest-round-trip")]
    [InlineData("window")]
    [InlineData("empty-window")]
    [InlineData("no-sample")]
    public void Estimates(string row)
    {
        var estimator = new ClockOffsetEstimator(16);
        OffsetEstimate estimate;
        switch (row)
        {
            case "symmetric":
                Probe(estimator, Start, Ms, Ms);
                Assert.True(estimator.TryEstimate(Start + 2 * Ms, out estimate));
                Assert.Equal(new OffsetEstimate(Offset, Ms, 2 * Ms), estimate);
                break;
            case "asymmetric":
                Probe(estimator, Start, 3 * Ms, Ms);
                Assert.True(estimator.TryEstimate(Start + 4 * Ms, out estimate));
                Assert.Equal(Offset + Ms, estimate.OffsetNs);
                Assert.Equal(2 * Ms, estimate.BoundNs);
                break;
            case "lowest-round-trip":
                Probe(estimator, Start, 3 * Ms, 2 * Ms, Offset + 10 * Ms);
                Probe(estimator, Start + 200 * Ms, Ms, Ms);
                Probe(estimator, Start + 400 * Ms, 2 * Ms, 4 * Ms, Offset - 10 * Ms);
                Assert.True(estimator.TryEstimate(Start + 500 * Ms, out estimate));
                Assert.Equal(new OffsetEstimate(Offset, Ms, 2 * Ms), estimate);
                break;
            case "window":
                Probe(estimator, Start, Ms, Ms);
                Probe(estimator, Start + 1_000 * Ms, 4 * Ms, 4 * Ms, Offset + 5 * Ms);
                Assert.True(estimator.TryEstimate(Start + 2_000 * Ms, out estimate));
                Assert.Equal(Offset, estimate.OffsetNs);
                Assert.True(estimator.TryEstimate(Start + 2_000 * Ms + 1, out estimate));
                Assert.Equal(new OffsetEstimate(Offset + 5 * Ms, 4 * Ms, 8 * Ms), estimate);
                break;
            case "empty-window":
                Probe(estimator, Start, Ms, Ms);
                Assert.True(estimator.TryEstimate(Start + 2 * Ms, out OffsetEstimate first));
                Assert.True(estimator.TryEstimate(Start + 10_000 * Ms, out estimate));
                Assert.Equal(first, estimate);
                break;
            default:
                Assert.False(estimator.TryEstimate(Start, out _));
                break;
        }
    }

    [Fact]
    public void TracksDrift()
    {
        var estimator = new ClockOffsetEstimator(32);
        const long up = Ms / 2;
        // 50 parts per million: the host clock gains one nanosecond every 20,000.
        static long OffsetAt(long client) => Offset + (client - Start) / 20_000;

        for (long k = 0; k < 3_000; k++)
        {
            long t1 = Start + k * 200 * Ms;
            long t2 = t1 + up + OffsetAt(t1 + up);
            long t4 = t1 + 2 * up;
            estimator.Add(t1, t2, t2, t4);

            Assert.True(estimator.TryEstimate(t4, out OffsetEstimate estimate));
            long error = Math.Abs(estimate.OffsetNs - OffsetAt(t4));
            Assert.True(error <= estimate.BoundNs + 200_000, $"probe {k}: error {error} ns, bound {estimate.BoundNs} ns");
        }
    }

    [Fact]
    public void NoAllocation()
    {
        var estimator = new ClockOffsetEstimator(16);
        for (long k = 0; k < 100; k++)
        {
            Probe(estimator, Start + k * 200 * Ms, Ms, Ms);
            estimator.TryEstimate(Start + k * 200 * Ms + 2 * Ms, out _);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (long k = 100; k < 10_100; k++)
        {
            Probe(estimator, Start + k * 200 * Ms, Ms, Ms);
            estimator.TryEstimate(Start + k * 200 * Ms + 2 * Ms, out _);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
