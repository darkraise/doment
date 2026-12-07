using Doment.Core.Seams;

namespace Doment.Simulation;

public sealed class SimulatedThreadScheduling(SchedulingResult result) : IMediaThreadScheduling
{
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public SchedulingResult Raise()
    {
        Interlocked.Increment(ref _calls);
        return result;
    }
}
