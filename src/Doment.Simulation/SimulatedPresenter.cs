using Doment.Core.Seams;
using Doment.Core.TestStream;

namespace Doment.Simulation;

/// <summary>
/// The test stream's presenter with codec faults applied. <see cref="CodecFaults.LoseDeviceOnceAt"/> is a refresh
/// index: the device is lost at the first refresh that comes due at or after it.
/// </summary>
public sealed class SimulatedPresenter(
    IMonotonicClock clock,
    SimulatedVideoFamily family,
    uint anchor,
    CodecFaults? faults = null,
    bool recreated = false
) : IFramePresenter
{
    private readonly CodecFaults _faults = faults ?? new CodecFaults();
    private readonly TestPresenter _inner = new(clock, family.Inner, anchor);

    // Start and Stop may come from another thread than the present thread's WaitRefresh.
    private volatile bool _started;
    private volatile bool _lost;

    public PresenterCapabilities Capabilities => _inner.Capabilities;

    public CodecStatus Start(VideoFormat format, int refreshHz)
    {
        // The inner start comes first, so that an unsupported format is refused as such whatever the faults.
        CodecStatus status = _inner.Start(format, refreshHz);
        if (status != CodecStatus.Ok)
        {
            return status;
        }

        status = _faults.StartFor(recreated);
        _started = status == CodecStatus.Ok;
        if (!_started)
        {
            _inner.Stop();
        }

        return status;
    }

    public void Submit(in DecodedFrame frame) => _inner.Submit(frame);

    public PresentStatus WaitRefresh(TimeSpan timeout, CancellationToken stop, out RefreshEvent refresh)
    {
        refresh = default;
        if (stop.IsCancellationRequested || !_started)
        {
            return PresentStatus.Stopped;
        }

        if (_lost || _faults.LoseDeviceAlways)
        {
            return PresentStatus.DeviceLost;
        }

        PresentStatus status = _inner.WaitRefresh(timeout, stop, out refresh);
        if (status == PresentStatus.Ok && _faults.LoseNow(refresh.Index))
        {
            _lost = true;
            refresh = default;
            return PresentStatus.DeviceLost;
        }

        return status;
    }

    public void Stop()
    {
        _started = false;
        _inner.Stop();
    }

    public void Dispose()
    {
        _started = false;
        _inner.Dispose();
    }
}
