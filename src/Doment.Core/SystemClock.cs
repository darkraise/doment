using System.Diagnostics;
using Doment.Core.Seams;

namespace Doment.Core;

public sealed class SystemClock : IMonotonicClock
{
    private static readonly long SpinTicks = Stopwatch.Frequency / 1000;

    private SystemClock() { }

    public static SystemClock Instance { get; } = new();

    public long Frequency => Stopwatch.Frequency;

    public long Now => Stopwatch.GetTimestamp();

    public bool WaitUntil(long ticks, CancellationToken stop)
    {
        while (true)
        {
            if (stop.IsCancellationRequested)
            {
                return false;
            }

            long remaining = ticks - Stopwatch.GetTimestamp();
            if (remaining <= 0)
            {
                return true;
            }

            long sleepMs = (remaining - SpinTicks) * 1000 / Stopwatch.Frequency;
            if (sleepMs > 0)
            {
                if (stop.WaitHandle.WaitOne((int)Math.Min(sleepMs, int.MaxValue)))
                {
                    return false;
                }
            }
            else
            {
                Thread.SpinWait(20);
            }
        }
    }
}
