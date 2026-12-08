using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.TestStream;

namespace Doment.Simulation;

/// <summary>The test stream's capture with its screen's faults applied.</summary>
public sealed class SimulatedCapture(SimulatedScreen screen) : IFrameCapture, IPixelReadback
{
    private readonly TestCapture _inner = new(screen.Inner);
    private bool _started;
    private bool _stopped;
    private bool _lost;

    public CaptureCapabilities Capabilities => _inner.Capabilities;

    public CaptureStatus Start(CaptureFormat format)
    {
        // The inner start comes first, so that an unsupported format is refused as such whatever the faults.
        CaptureStatus status = _inner.Start(format);
        if (status != CaptureStatus.Ok)
        {
            return status;
        }

        if (screen.Faults.StartUnavailable)
        {
            _inner.Stop();
            return CaptureStatus.Unavailable;
        }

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

        ScreenFaults faults = screen.Faults;
        if (_lost || faults.LoseDeviceAlways)
        {
            return CaptureStatus.DeviceLost;
        }

        if (faults.TimeoutOnly)
        {
            IMonotonicClock clock = screen.Clock;
            long deadline = clock.Now + Timeouts.Ticks(timeout, clock.Frequency);
            return clock.WaitUntil(deadline, stop) ? CaptureStatus.Timeout : CaptureStatus.Stopped;
        }

        long next = screen.Inner.LastReturned + 1;
        CaptureStatus status = _inner.WaitFrame(timeout, stop, out frame);
        if (
            status == CaptureStatus.Ok
            && faults.LoseDeviceOnceAt is long at
            && !screen.LostOnce
            && next <= at
            && at <= frame.Sequence
        )
        {
            // The frame is taken back, so that a recreated capture starts where this one stood.
            screen.Inner.LastReturned = next - 1;
            screen.LostOnce = true;
            _lost = true;
            frame = default;
            return CaptureStatus.DeviceLost;
        }

        return status;
    }

    public int ReadPixels(in CapturedFrame frame, Span<byte> destination) => _inner.ReadPixels(frame, destination);

    public void Release(in CapturedFrame frame) => _inner.Release(frame);

    public void Stop()
    {
        _stopped = true;
        _inner.Stop();
    }

    public void Dispose()
    {
        _stopped = true;
        _inner.Dispose();
    }
}
