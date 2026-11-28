namespace Doment.Core.Timing;

public readonly record struct StageStats(int Count, long? P50Ns, long? P99Ns, long? MinNs, long? MaxNs);

public static class Percentiles
{
    /// <summary>The nearest-rank <paramref name="p"/> quantile of sorted values: the value at index ceil(p * n) - 1.</summary>
    public static long NearestRank(ReadOnlySpan<long> sorted, double p) =>
        sorted[Math.Max(0, (int)Math.Ceiling(p * sorted.Length) - 1)];

    /// <summary>Sorts <paramref name="values"/> in place.</summary>
    public static StageStats Of(Span<long> values)
    {
        if (values.IsEmpty)
        {
            return new StageStats(0, null, null, null, null);
        }

        values.Sort();
        return new StageStats(values.Length, NearestRank(values, 0.5), NearestRank(values, 0.99), values[0], values[^1]);
    }
}
