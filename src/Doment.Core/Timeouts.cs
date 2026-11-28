namespace Doment.Core;

public static class Timeouts
{
    // A negative timeout (Timeout.InfiniteTimeSpan included) would read as already passed, and a very long one
    // overflows the deadline arithmetic, so both are caller errors.
    public static readonly TimeSpan Longest = TimeSpan.FromDays(1);

    public static long Ticks(TimeSpan timeout, long frequency)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, Longest);
        return (long)(timeout.TotalSeconds * frequency);
    }
}
