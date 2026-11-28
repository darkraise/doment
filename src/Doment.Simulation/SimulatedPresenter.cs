using Doment.Core;
using Doment.Core.Seams;

namespace Doment.Simulation;

/// <summary>
/// A presenter on a simulated refresh grid (spec section 4): the grid starts at the first <see cref="Submit"/>, and
/// restarts once at the stamp of the first frame numbered at or above the anchor. Each refresh shows the
/// highest-numbered frame stamped at or before its instant, whenever the present thread wakes.
/// </summary>
public sealed class SimulatedPresenter(
    IMonotonicClock clock,
    SimulatedVideoFamily family,
    uint anchor,
    CodecFaults? faults = null,
    bool recreated = false
) : IFramePresenter
{
    // Frames waiting for their refresh, oldest first, numbers and stamps strictly increasing, at most one per refresh.
    // A present thread this many refreshes behind loses its oldest waiting frame to the newest.
    private const int Capacity = 512;

    private readonly CodecFaults _faults = faults ?? new CodecFaults();
    private readonly Lock _lock = new();
    private readonly DecodedFrame[] _pending = new DecodedFrame[Capacity];
    private readonly long[] _stamps = new long[Capacity];
    private int _head;
    private int _count;
    private bool _started;
    private bool _lost;
    private int _refreshHz;
    private bool _gridStarted;
    private long _origin;
    private bool _restarted;
    private long _restartIndex;
    private long _restartOrigin;
    private long _nextIndex;
    private bool _hasHighest;
    private uint _highest;
    private bool _hasShown;
    private DecodedFrame _shown;

    public PresenterCapabilities Capabilities { get; } = new(10, 360);

    public CodecStatus Start(VideoFormat format, int refreshHz)
    {
        if (
            format.Width < 1
            || format.Height < 1
            || refreshHz < Capabilities.MinRefreshHz
            || refreshHz > Capabilities.MaxRefreshHz
        )
        {
            return CodecStatus.Unsupported;
        }

        CodecStatus status = _faults.StartFor(recreated);
        lock (_lock)
        {
            ReleaseAll();
            _started = status == CodecStatus.Ok;
            _refreshHz = refreshHz;
            _gridStarted = false;
            _restarted = false;
            _nextIndex = 0;
            _hasHighest = false;
        }
        return status;
    }

    public void Submit(in DecodedFrame frame)
    {
        if (!family.Owns(frame))
        {
            return;
        }

        lock (_lock)
        {
            long stamp = clock.Now;
            if (!_started || (_hasHighest && frame.FrameNumber <= _highest))
            {
                family.Release(frame);
                return;
            }

            _hasHighest = true;
            _highest = frame.FrameNumber;
            if (!_gridStarted)
            {
                _gridStarted = true;
                _origin = stamp;
            }
            if (!_restarted && frame.FrameNumber >= anchor)
            {
                Restart(stamp);
            }

            // A waiting frame whose refresh is also this one's never shows.
            while (_count > 0 && InstantAtOrAfter(_stamps[Slot(_count - 1)]) >= stamp)
            {
                _count--;
                family.Release(_pending[Slot(_count)]);
            }
            if (_count == Capacity)
            {
                family.Release(_pending[_head]);
                _head = (_head + 1) % Capacity;
                _count--;
            }
            _pending[Slot(_count)] = frame;
            _stamps[Slot(_count)] = stamp;
            _count++;
        }
    }

    public PresentStatus WaitRefresh(TimeSpan timeout, CancellationToken stop, out RefreshEvent refresh)
    {
        refresh = default;
        long deadline = clock.Now + Timeouts.Ticks(timeout, clock.Frequency);
        while (true)
        {
            if (stop.IsCancellationRequested)
            {
                return PresentStatus.Stopped;
            }

            long instant;
            long period;
            lock (_lock)
            {
                if (!_started)
                {
                    return PresentStatus.Stopped;
                }
                if (_lost || _faults.LoseDeviceAlways)
                {
                    return PresentStatus.DeviceLost;
                }

                period = clock.Frequency / _refreshHz;
                instant = _gridStarted ? Instant(_nextIndex) : long.MaxValue;
                if (instant <= clock.Now)
                {
                    if (_faults.LoseNow(_nextIndex))
                    {
                        _lost = true;
                        return PresentStatus.DeviceLost;
                    }
                    refresh = Resolve(instant);
                    return PresentStatus.Ok;
                }
            }

            long now = clock.Now;
            if (now >= deadline)
            {
                return PresentStatus.Timeout;
            }
            // At most one period at a time: a first Submit or the restart can bring the next instant closer.
            if (!clock.WaitUntil(Math.Min(Math.Min(instant, deadline), now + period), stop))
            {
                return PresentStatus.Stopped;
            }
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            _started = false;
            ReleaseAll();
        }
    }

    public void Dispose() => Stop();

    private RefreshEvent Resolve(long instant)
    {
        bool isNew = false;
        while (_count > 0 && _stamps[_head] <= instant)
        {
            if (_hasShown)
            {
                family.Release(_shown);
            }
            _shown = _pending[_head];
            _hasShown = true;
            isNew = true;
            _head = (_head + 1) % Capacity;
            _count--;
        }
        var refresh = new RefreshEvent(_nextIndex, instant, _shown.FrameNumber, isNew);
        _nextIndex++;
        return refresh;
    }

    private void Restart(long stamp)
    {
        long k = -1;
        while (FirstGrid(k + 1) <= stamp)
        {
            k++;
        }
        _restarted = true;
        _restartIndex = k + 1;
        _restartOrigin = stamp;
    }

    private long Instant(long index) =>
        _restarted && index >= _restartIndex ? Offset(_restartOrigin, index - _restartIndex) : FirstGrid(index);

    private long FirstGrid(long index) => Offset(_origin, index);

    // Refresh j of a grid that starts at origin: origin + (j + 0.5) * Frequency / refreshHz.
    private long Offset(long origin, long j) => origin + ((2 * j + 1) * clock.Frequency) / (2L * _refreshHz);

    // The instant of the first refresh still to come at or after a stamp.
    private long InstantAtOrAfter(long stamp)
    {
        long index = _nextIndex;
        while (Instant(index) < stamp)
        {
            index++;
        }
        return Instant(index);
    }

    private int Slot(int offset) => (_head + offset) % Capacity;

    private void ReleaseAll()
    {
        for (int i = 0; i < _count; i++)
        {
            family.Release(_pending[Slot(i)]);
        }
        _head = 0;
        _count = 0;
        if (_hasShown)
        {
            family.Release(_shown);
            _hasShown = false;
        }
    }
}
