using Doment.Core.Timing;

namespace Doment.Core.Tests;

public sealed class PercentilesTests
{
    [Theory]
    [InlineData(1, 5L, 5L)]
    [InlineData(100, 50L, 99L)]
    [InlineData(1_000, 500L, 990L)]
    public void NearestRank(int n, long p50, long p99)
    {
        long[] values = n == 1 ? [5] : [.. Enumerable.Range(1, n).Select(v => (long)v).Reverse()];

        StageStats stats = Percentiles.Of(values);

        Assert.Equal(new StageStats(n, p50, p99, values.Min(), values.Max()), stats);
        Assert.Equal(p50, Percentiles.NearestRank(values, 0.5));
    }

    [Fact]
    public void NegativeValuesAndNone()
    {
        long[] values = [2, -3, 0];

        Assert.Equal(new StageStats(3, 0, 2, -3, 2), Percentiles.Of(values));
        Assert.Equal(new StageStats(0, null, null, null, null), Percentiles.Of([]));
    }
}
