using Doment.Core.Seams;
using Doment.Core.TestStream;

namespace Doment.Simulation;

public sealed record ScreenFaults(
    long? LoseDeviceOnceAt = null,
    bool LoseDeviceAlways = false,
    bool StartUnavailable = false,
    bool TimeoutOnly = false
);

/// <summary>The test stream's screen with faults for the captures on it.</summary>
public sealed class SimulatedScreen(IMonotonicClock clock, ScreenFaults? faults = null)
{
    public IMonotonicClock Clock { get; } = clock;

    public ScreenFaults Faults { get; } = faults ?? new ScreenFaults();

    internal TestScreen Inner { get; } = new(clock);

    internal bool LostOnce { get; set; }
}
