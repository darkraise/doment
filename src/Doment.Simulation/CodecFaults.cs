using Doment.Core.Seams;

namespace Doment.Simulation;

/// <summary>
/// Faults for a simulated encoder, decoder or presenter. One instance is shared by every instance a factory creates,
/// so "lost once" outlives a recreation. For the presenter, <see cref="LoseDeviceOnceAt"/> is a refresh index and the
/// invalid-data range is unused.
/// </summary>
public sealed class CodecFaults
{
    public CodecStatus? StartStatus { get; init; }

    public CodecStatus? RestartStatus { get; init; }

    public long? LoseDeviceOnceAt { get; init; }

    public bool LoseDeviceAlways { get; init; }

    public long? InvalidDataFrom { get; init; }

    public long? InvalidDataTo { get; init; }

    internal bool LostOnce { get; private set; }

    internal CodecStatus StartFor(bool recreated) => (recreated ? RestartStatus : StartStatus) ?? CodecStatus.Ok;

    // At or after, so a frame number skipped by the stream still loses the device.
    internal bool LoseNow(long at)
    {
        if (LoseDeviceOnceAt is long once && !LostOnce && at >= once)
        {
            LostOnce = true;
            return true;
        }
        return false;
    }

    internal bool InvalidAt(long number) => number >= InvalidDataFrom && number <= InvalidDataTo;
}
