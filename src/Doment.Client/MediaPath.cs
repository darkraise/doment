using Doment.Core.Seams;
using Doment.Core.TestStream;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Protocol.Media;

namespace Doment.Client;

// What became of a frame handed to the path.
internal enum FrameOutcome
{
    // The sink refused the bytes.
    Refused,
    DecodeFailed,
    Decoded,
}

// The decode and present path (spec sections 4 and 8). The session's main thread hands it each complete frame; one
// dedicated present thread takes the refreshes.
internal sealed class MediaPath
{
    public const int SteadyFrom = 100;
    public const int SteadyTo = 1100;
    private const int LossesInARow = 3;
    private static readonly TimeSpan RefreshSlice = TimeSpan.FromMilliseconds(250);

    private readonly IFrameSink _sink;
    private readonly Func<IVideoDecoder> _decoders;
    private readonly Func<IFramePresenter> _presenters;
    private readonly VideoFormat _format;
    private readonly int _refreshHz;
    private readonly IMonotonicClock _clock;

    // Taken by Submit on the decoding thread, by the present thread when it replaces the presenter or drains, and by
    // Close on the thread that finishes the session.
    // A monitor, not a Lock: a Lock's first contended entry allocates its wait event on the waiting thread, which may
    // be in its steady state by then.
    private readonly object _presentLock = new();
    private IVideoDecoder? _decoder;
    private IFramePresenter? _presenter;
    private bool _decoding;
    private int _decoderLosses;
    private int _presenterLosses;
    private string? _failure;
    private bool _presenting;
    private bool _submitted;
    private long _refreshes;
    private long _allocatedAtSteadyFrom;
    private long _presentSteadyAllocatedBytes = -1;
    private long _lastSubmit;
    private volatile bool _draining;
    private Thread? _thread;

    public MediaPath(
        StreamParameters requested,
        IFrameSink sink,
        Func<IVideoDecoder> decoders,
        Func<IFramePresenter> presenters,
        PresentOptions present,
        IMonotonicClock clock
    )
    {
        _sink = sink;
        _decoders = decoders;
        _presenters = presenters;
        _format = new VideoFormat(requested.Width, requested.Height, requested.FramesPerSecond);
        _refreshHz = present.RefreshHz;
        _clock = clock;
        Timeline = new FrameTimeline(requested.Frames, present.DeadlineMs);
    }

    public FrameTimeline Timeline { get; }

    // "decoder <status>" or "presenter <status>": set when a start fails or a seam is lost for good; the first wins.
    public string? Failure => Volatile.Read(ref _failure);

    public bool Start()
    {
        _decoder = _decoders();
        CodecStatus status = _decoder.Start(_format);
        if (status != CodecStatus.Ok)
        {
            Fail("decoder", status);
            Close();
            return false;
        }

        _presenter = _presenters();
        status = _presenter.Start(_format, _refreshHz);
        if (status != CodecStatus.Ok)
        {
            Fail("presenter", status);
            Close();
            return false;
        }

        _decoding = true;
        _presenting = true;
        return true;
    }

    public void StartPresenting()
    {
        _thread = new Thread(Present) { IsBackground = true, Name = "doment-client-present" };
        _thread.Start();
    }

    // Called once the decoding thread has stopped handing frames over: no Submit follows.
    public void Finish()
    {
        _draining = true;
        _thread?.Join();
        Close();
    }

    public void StartSink(int framesPerSecond) => _sink.Start(framesPerSecond);

    // Null unless the sink is a verifying one; read on the decoding thread or after it stopped.
    public SinkRefusal? FirstRefusal => (_sink as VerifyingSink)?.FirstRefusal;

    public FrameOutcome Decode(uint frameNumber, ReadOnlySpan<byte> bytes)
    {
        FrameVerdict verdict = _sink.Frame(frameNumber, bytes);
        if (verdict != FrameVerdict.Ok)
        {
            Timeline.Refused(frameNumber, verdict);
            return FrameOutcome.Refused;
        }

        // Integrity fixtures write capture instant 0 beside real Timing instants by design: only a sink that runs every
        // check hands the header's capture instant on for the capture-mismatch comparison.
        Timeline.Verified(
            frameNumber,
            _sink is VerifyingSink { Checks: SinkChecks.All } && ReferenceFrames.TryReadHeader(bytes, out FrameHeader header)
                ? header.CaptureNs
                : null
        );

        if (!_decoding || _decoder is null)
        {
            Timeline.DecodeFailed(frameNumber);
            return FrameOutcome.DecodeFailed;
        }

        CodecStatus status = _decoder.Decode(frameNumber, bytes, out DecodedFrame decoded);
        if (status != CodecStatus.Ok)
        {
            Timeline.DecodeFailed(frameNumber);
            if (status == CodecStatus.DeviceLost)
            {
                ReplaceDecoder();
            }

            return FrameOutcome.DecodeFailed;
        }

        _decoderLosses = 0;
        Timeline.Decoded(frameNumber, Nanoseconds.FromTicks(_clock.Now, _clock.Frequency));
        lock (_presentLock)
        {
            if (_presenting && _presenter is not null)
            {
                _presenter.Submit(decoded);
                _submitted = true;
                _lastSubmit = _clock.Now;
            }
            else
            {
                // Decoded after presentation stopped: released unsubmitted, so it counts as replaced.
                _decoder.Release(decoded);
            }
        }

        return FrameOutcome.Decoded;
    }

    private void Present()
    {
        bool refreshed = false;
        long lastRefresh = 0;
        while (true)
        {
            if (_draining && Drained(refreshed, lastRefresh))
            {
                return;
            }

            IFramePresenter? presenter = _presenter;
            if (presenter is null)
            {
                return;
            }

            PresentStatus status = presenter.WaitRefresh(RefreshSlice, CancellationToken.None, out RefreshEvent refresh);
            switch (status)
            {
                case PresentStatus.Ok:
                    Timeline.Refreshed(
                        Nanoseconds.FromTicks(refresh.Ticks, _clock.Frequency),
                        refresh.FrameNumber,
                        refresh.IsNew
                    );
                    refreshed = true;
                    lastRefresh = refresh.Ticks;
                    _presenterLosses = 0;
                    MeasureSteady();
                    break;

                case PresentStatus.Timeout when !_draining:
                    break;

                case PresentStatus.DeviceLost when ReplacePresenter():
                    break;

                default:
                    // Stopped, lost for good, or no refresh within a slice while draining: nothing more will show.
                    return;
            }
        }
    }

    public long? PresentSteadyAllocatedBytes =>
        Volatile.Read(ref _presentSteadyAllocatedBytes) is >= 0 and var bytes ? bytes : null;

    private void MeasureSteady()
    {
        long refreshes = ++_refreshes;
        if (refreshes == SteadyFrom)
        {
            _allocatedAtSteadyFrom = GC.GetAllocatedBytesForCurrentThread();
        }
        else if (refreshes == SteadyTo)
        {
            Volatile.Write(ref _presentSteadyAllocatedBytes, GC.GetAllocatedBytesForCurrentThread() - _allocatedAtSteadyFrom);
        }
    }

    // The end of presentation (spec section 8): the first refresh at or after the last Submit.
    private bool Drained(bool refreshed, long lastRefresh)
    {
        lock (_presentLock)
        {
            return !_presenting || !_submitted || (refreshed && lastRefresh >= _lastSubmit);
        }
    }

    // On the decoding thread. Frames already submitted stay valid: their surfaces belong to the family.
    private void ReplaceDecoder()
    {
        _decoder?.Dispose();
        _decoder = null;
        if (++_decoderLosses == LossesInARow)
        {
            _decoding = false;
            Fail("decoder", CodecStatus.DeviceLost);
            return;
        }

        IVideoDecoder next = _decoders();
        CodecStatus status = next.Start(_format);
        if (status != CodecStatus.Ok)
        {
            next.Dispose();
            _decoding = false;
            Fail("decoder", status);
            return;
        }

        _decoder = next;
    }

    // On the present thread, under the lock Submit takes. The old presenter releases the frames it held unshown,
    // which count as replaced; false when presentation stops for good.
    private bool ReplacePresenter()
    {
        lock (_presentLock)
        {
            _presenter?.Dispose();
            _presenter = null;
            _submitted = false;
            if (++_presenterLosses == LossesInARow)
            {
                _presenting = false;
                Fail("presenter", CodecStatus.DeviceLost);
                return false;
            }

            IFramePresenter next = _presenters();
            CodecStatus status = next.Start(_format, _refreshHz);
            if (status != CodecStatus.Ok)
            {
                next.Dispose();
                _presenting = false;
                Fail("presenter", status);
                return false;
            }

            _presenter = next;
            return true;
        }
    }

    private void Fail(string seam, CodecStatus status) =>
        Interlocked.CompareExchange(ref _failure, seam + " " + status.ToString(), null);

    private void Close()
    {
        lock (_presentLock)
        {
            _presenting = false;
            _presenter?.Dispose();
            _presenter = null;
        }

        _decoder?.Dispose();
        _decoder = null;
    }
}
