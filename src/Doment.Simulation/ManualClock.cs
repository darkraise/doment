using Doment.Core.Seams;

namespace Doment.Simulation;

public sealed class ManualClock : IMonotonicClock
{
    private long _now;

    public long Frequency => 1_000_000;

    public long Now => Volatile.Read(ref _now);

    public bool WaitUntil(long ticks, CancellationToken stop)
    {
        if (stop.IsCancellationRequested)
        {
            return false;
        }

        if (ticks > Now)
        {
            Volatile.Write(ref _now, ticks);
        }

        return true;
    }
}
