namespace Doment.Core.Timing;

public static class Nanoseconds
{
    // Int128 holds ticks * 1e9 for any long ticks, so the result is exact whenever it fits in a long.
    public static long FromTicks(long ticks, long frequency) => checked((long)((Int128)ticks * 1_000_000_000 / frequency));
}
