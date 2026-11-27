using System.Diagnostics;

namespace Doment.Bench;

internal interface IBenchClock
{
    long NowMicroseconds { get; }
}

internal sealed class MonotonicClock : IBenchClock
{
    public long NowMicroseconds
    {
        get
        {
            long ticks = Stopwatch.GetTimestamp();
            long frequency = Stopwatch.Frequency;
            return ticks / frequency * 1_000_000 + ticks % frequency * 1_000_000 / frequency;
        }
    }
}
