using Doment.Core.Seams;

namespace Doment.Simulation;

public sealed record ScreenFaults(
    long? LoseDeviceOnceAt = null,
    bool LoseDeviceAlways = false,
    bool StartUnavailable = false,
    bool TimeoutOnly = false
);

public sealed class SimulatedScreen(IMonotonicClock clock, ScreenFaults? faults = null)
{
    public IMonotonicClock Clock { get; } = clock;

    public ScreenFaults Faults { get; } = faults ?? new ScreenFaults();

    internal CaptureFormat Format { get; private set; }

    internal long StartTick { get; private set; } = -1;

    internal long LastReturned { get; set; } = -1;

    internal bool LostOnce { get; set; }

    internal void Started(CaptureFormat format)
    {
        if (StartTick < 0)
        {
            StartTick = Clock.Now;
            Format = format;
        }
    }

    // Rounded up, so that HighestDue(Due(k)) is k despite integer division.
    internal long Due(long sequence) =>
        StartTick + (((sequence * Clock.Frequency) + Format.FramesPerSecond - 1) / Format.FramesPerSecond);

    internal long HighestDue(long now) => (now - StartTick) * Format.FramesPerSecond / Clock.Frequency;
}
