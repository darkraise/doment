using Doment.Core.Timing;

namespace Doment.Core.Tests;

public sealed class NanosecondsTests
{
    [Theory]
    [InlineData(0L, 1_000_000_000L, 0L)]
    [InlineData(987_654_321L, 1_000_000_000L, 987_654_321L)]
    [InlineData(12_345L, 10_000_000L, 1_234_500L)]
    [InlineData(long.MaxValue / 1_000_000_000 * 3, 3L, long.MaxValue / 1_000_000_000 * 1_000_000_000)]
    public void FromTicks(long ticks, long frequency, long expected) =>
        Assert.Equal(expected, Nanoseconds.FromTicks(ticks, frequency));

    [Fact]
    public void FromTicksOutsideLongThrows() =>
        Assert.Throws<OverflowException>(() => Nanoseconds.FromTicks(long.MaxValue / 2, 3));
}
