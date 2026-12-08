using Doment.Core.Seams;

namespace Doment.Core.TestStream;

/// <summary>The test stream's screen: frame k is due k frame intervals after the first capture started on it.</summary>
public sealed class TestScreen(IMonotonicClock clock)
{
    public IMonotonicClock Clock { get; } = clock;

    /// <summary>
    /// The sequence of the last frame a capture returned, -1 before the first. A capture that takes a frame back
    /// sets it to what it was, and the next capture on this screen starts from there.
    /// </summary>
    public long LastReturned { get; set; } = -1;

    internal CaptureFormat Format { get; private set; }

    internal long StartTick { get; private set; } = -1;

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
