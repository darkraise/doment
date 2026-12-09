using Doment.Core.Seams;

namespace Doment.Core.TestStream;

/// <summary>Captures the synthetic pattern off a <see cref="TestScreen"/>.</summary>
public sealed class TestCapture(TestScreen screen) : IFrameCapture, IPixelReadback
{
    private readonly Surface _surface = new();
    private bool _started;
    private bool _stopped;

    public CaptureCapabilities Capabilities { get; } = new(7680, 7680, 120);

    public CaptureStatus Start(CaptureFormat format)
    {
        if (
            format.Width < 1
            || format.Height < 1
            || format.FramesPerSecond < 1
            || format.Width > Capabilities.MaxWidth
            || format.Height > Capabilities.MaxHeight
            || format.FramesPerSecond > Capabilities.MaxFramesPerSecond
        )
        {
            return CaptureStatus.Unsupported;
        }

        screen.Started(format);
        _started = true;
        _stopped = false;
        return CaptureStatus.Ok;
    }

    public CaptureStatus WaitFrame(TimeSpan timeout, CancellationToken stop, out CapturedFrame frame)
    {
        frame = default;
        if (!_started || _stopped || stop.IsCancellationRequested)
        {
            return CaptureStatus.Stopped;
        }

        IMonotonicClock clock = screen.Clock;
        long now = clock.Now;
        long deadline = now + Timeouts.Ticks(timeout, clock.Frequency);
        long next = screen.LastReturned + 1;
        long due = screen.Due(next);
        if (due > deadline)
        {
            return clock.WaitUntil(deadline, stop) ? CaptureStatus.Timeout : CaptureStatus.Stopped;
        }

        if (due > now && !clock.WaitUntil(due, stop))
        {
            return CaptureStatus.Stopped;
        }

        long sequence = Math.Max(next, screen.HighestDue(clock.Now));
        screen.LastReturned = sequence;
        frame = new CapturedFrame(sequence, screen.Due(sequence), screen.Format.Width, screen.Format.Height, _surface);
        return CaptureStatus.Ok;
    }

    public int ReadPixels(in CapturedFrame frame, Span<byte> destination)
    {
        int length = frame.Width * frame.Height * 4;
        SyntheticPattern.Fill(frame.Sequence, frame.Width, frame.Height, destination);
        return length;
    }

    public void Release(in CapturedFrame frame) { }

    public void Stop() => _stopped = true;

    public void Dispose() => _stopped = true;

    /// <summary>Whether a test capture produced the frame.</summary>
    public static bool Owns(in CapturedFrame frame) => frame.Surface is Surface;

    private sealed class Surface : IFrameSurface { }
}
