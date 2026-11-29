using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using Doment.Core.Seams;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Protocol.Skeleton;

namespace Doment.Client;

public sealed class ClientSession(
    IDatagramSocket socket,
    IPEndPoint host,
    StreamParameters requested,
    IFrameSink sink,
    Func<IVideoDecoder> decoders,
    Func<IFramePresenter> presenters,
    PresentOptions present,
    IMonotonicClock clock,
    TimeSpan timeout
)
{
    private const int Hellos = 25;
    private const int SteadyFrom = 100;
    private const int SteadyTo = 1100;
    private const int EstimatorSamples = 64;
    private static readonly TimeSpan ReceiveSlice = TimeSpan.FromMilliseconds(20);

    private readonly SocketAddress _host = host.Serialize();
    private readonly MediaPath _media = new(requested, sink, decoders, presenters, present, clock);
    private readonly long[] _rejected = new long[(int)Rejection.AcceptMismatch + 1];
    private readonly byte[] _receiveBuffer = new byte[SkeletonLimits.MaxDatagram * 2];
    private readonly byte[] _replyBuffer = new byte[SkeletonLimits.HeaderBytes];
    private readonly ClockOffsetEstimator _estimator = new(EstimatorSamples);
    private uint _session;
    private volatile bool _stopReceiving;
    private volatile bool _started;
    private volatile bool _accepted;
    private int _busy;
    private long _lastHeard;
    private long _firstEndAt = -1;
    private uint _ringDrops;
    private uint _encodeFailures;
    private uint _framesSent;
    private EndReason? _workerEnd;
    private long _probesSent;
    private long _probesAnswered;
    private long _minRoundTripNs = long.MaxValue;
    private long _steadyAllocatedBytes = -1;
    private long _mainSteadyAllocatedBytes = -1;
    private long _framesCompleted;
    private uint _publishedProbe;
    private uint _highestReply;
    private ulong _seenReplies;

    // Read after Run returns.
    public FrameTimeline Timeline => _media.Timeline;

    public long? MainSteadyAllocatedBytes => Volatile.Read(ref _mainSteadyAllocatedBytes) is >= 0 and var bytes ? bytes : null;

    public long? PresentSteadyAllocatedBytes => _media.PresentSteadyAllocatedBytes;

    public long? ReceiveSteadyAllocatedBytes => Volatile.Read(ref _steadyAllocatedBytes) is >= 0 and var bytes ? bytes : null;

    // The socket stays open: it belongs to the caller.
    public ClientResult Run(CancellationToken interrupt)
    {
        do
        {
            _session = BinaryPrimitives.ReadUInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
        } while (_session == 0);

        if (!_media.Start())
        {
            return Result(noAnswer: false, ended: false);
        }

        long frequency = clock.Frequency;
        long helloInterval = frequency / 5;
        long keepaliveInterval = frequency / 2;
        long probeInterval = frequency / 5;
        long byeWindow = frequency / 2;
        long stall = 3 * frequency;
        long start = clock.Now;
        long deadline = start + (long)(timeout.TotalSeconds * frequency);
        var control = new byte[SkeletonLimits.MaxDatagram];

        Send(control, SkeletonWriter.WriteHello(control, _session, requested));
        int hellos = 1;
        long nextHello = start + helloInterval;
        long nextKeepalive = long.MaxValue;
        long nextProbe = long.MaxValue;
        uint probes = 0;
        var receiver = new Thread(Receive) { IsBackground = true, Name = "doment-client-receive" };
        receiver.Start();
        _media.StartPresenting();

        bool noAnswer = false;
        try
        {
            long allocatedAtSteadyFrom = -1;
            while (true)
            {
                long now = clock.Now;
                if (interrupt.IsCancellationRequested || Volatile.Read(ref _busy) != 0 || now >= deadline)
                {
                    break;
                }

                long endedAt = Volatile.Read(ref _firstEndAt);
                if (endedAt >= 0 && now >= endedAt + byeWindow)
                {
                    break;
                }

                if (!_started)
                {
                    // An End whose Accept was lost still ends the session: no Hello after it.
                    if (endedAt < 0 && now >= nextHello)
                    {
                        if (hellos == Hellos)
                        {
                            noAnswer = true;
                            break;
                        }

                        Send(control, SkeletonWriter.WriteHello(control, _session, requested));
                        hellos++;
                        nextHello += helloInterval;
                    }
                }
                else
                {
                    if (nextKeepalive == long.MaxValue)
                    {
                        nextKeepalive = now;
                        nextProbe = now;
                    }

                    if (now >= nextKeepalive)
                    {
                        Send(control, SkeletonWriter.WriteKeepalive(control, _session));
                        nextKeepalive += keepaliveInterval;
                    }

                    if (endedAt < 0 && now >= nextProbe)
                    {
                        // Published before t1 is taken, so a reply that beats the send is still accepted.
                        Volatile.Write(ref _publishedProbe, ++probes);
                        _probesSent++;
                        ulong t1 = (ulong)Nanoseconds.FromTicks(clock.Now, frequency);
                        Send(control, SkeletonWriter.WriteProbe(control, _session, probes, t1));
                        nextProbe += probeInterval;
                    }

                    if (endedAt < 0 && now - Volatile.Read(ref _lastHeard) >= stall)
                    {
                        break;
                    }
                }

                // This thread sends a Probe every 200 ms, too few units of its own, so it reads its counter at its first
                // iteration after the session's 100th and 1,100th complete frame.
                if (Volatile.Read(ref _mainSteadyAllocatedBytes) < 0)
                {
                    long completed = Volatile.Read(ref _framesCompleted);
                    if (allocatedAtSteadyFrom < 0 && completed >= SteadyFrom)
                    {
                        allocatedAtSteadyFrom = GC.GetAllocatedBytesForCurrentThread();
                    }
                    else if (allocatedAtSteadyFrom >= 0 && completed >= SteadyTo)
                    {
                        Volatile.Write(
                            ref _mainSteadyAllocatedBytes,
                            GC.GetAllocatedBytesForCurrentThread() - allocatedAtSteadyFrom
                        );
                    }
                }

                clock.WaitUntil(Math.Min(now + frequency / 100, deadline), interrupt);
            }
        }
        finally
        {
            // The receiver stops first, so that an End it handles is either in the result or never seen. On a
            // throw, this still stops both threads and releases the decoder and presenter.
            _stopReceiving = true;
            receiver.Join();
            _media.Finish();
        }

        bool ended = Volatile.Read(ref _firstEndAt) >= 0;
        if (_started && !ended && Volatile.Read(ref _busy) == 0)
        {
            Send(control, SkeletonWriter.WriteBye(control, _session));
        }

        return Result(noAnswer, ended);
    }

    private ClientResult Result(bool noAnswer, bool ended)
    {
        var rejected = new List<KeyValuePair<string, long>>();
        for (int i = 1; i < _rejected.Length; i++)
        {
            if (_rejected[i] > 0)
            {
                rejected.Add(new KeyValuePair<string, long>(((Rejection)i).Identifier(), _rejected[i]));
            }
        }

        BusyReason? busy = _busy == 0 ? null : (BusyReason)_busy;
        string? failure = _media.Failure;
        int exitCode =
            failure is not null ? 6
            : noAnswer && !ended ? 4
            : busy is not null ? 5
            : !ended ? 3
            : _media.Reassembler.Corrupt > 0 ? 1
            : 0;
        EndCounts? end = _workerEnd is { } reason ? new EndCounts(_framesSent, _ringDrops, _encodeFailures, reason) : null;
        var report = new HarnessReportModel
        {
            Session = _session,
            Peer = host.ToString(),
            Width = requested.Width,
            Height = requested.Height,
            Fps = requested.FramesPerSecond,
            RefreshHz = present.RefreshHz,
            DeadlineMs = present.DeadlineMs,
            Requested = requested.Frames,
            Accepted = _accepted,
            Ended = ended,
            ExitCode = exitCode,
            Busy = busy,
            Rejected = rejected,
            WorkerEnd = _workerEnd,
            ProbesSent = _probesSent,
            ProbesAnswered = _probesAnswered,
            MinRoundTripNs = _probesAnswered > 0 ? _minRoundTripNs : null,
            Timeline = Timeline.Summarize(end, requested.Frames),
        };
        return new ClientResult(
            _session,
            host.ToString(),
            requested.Frames,
            _accepted,
            _media.Reassembler.Complete,
            _media.Reassembler.Incomplete,
            _media.Reassembler.Late,
            requested.Frames - _media.Reassembler.Complete - _media.Reassembler.Incomplete,
            _media.Reassembler.Corrupt,
            _media.Reassembler.OutOfOrder,
            _ringDrops,
            rejected,
            ended,
            exitCode,
            busy,
            report,
            failure
        );
    }

    private void Send(byte[] buffer, int length) => socket.Send(buffer.AsSpan(0, length), _host);

    private void Receive()
    {
        var from = new SocketAddress(_host.Family);
        long completedAtSteadyFrom = 0;
        bool steadyFromTaken = false;
        while (!_stopReceiving)
        {
            if (!socket.TryReceive(_receiveBuffer, from, ReceiveSlice, out int length))
            {
                continue;
            }

            long now = clock.Now;
            if (!from.Equals(_host))
            {
                continue;
            }

            Rejection rejection = SkeletonParser.Parse(_receiveBuffer.AsSpan(0, length), out SkeletonMessage message);
            if (rejection != Rejection.None)
            {
                _rejected[(int)rejection]++;
                continue;
            }

            if (message.Session != _session)
            {
                continue;
            }

            switch (message.Type)
            {
                case MessageType.Accept:
                    Heard(now);
                    if (message.Parameters != requested)
                    {
                        _rejected[(int)Rejection.AcceptMismatch]++;
                        break;
                    }

                    _accepted = true;
                    _started = true;
                    break;

                case MessageType.Busy:
                    Heard(now);
                    if (!_started)
                    {
                        Interlocked.CompareExchange(ref _busy, (int)message.Busy, 0);
                    }

                    break;

                case MessageType.Fragment:
                    Heard(now);
                    _started = true;
                    long before = _media.Reassembler.Complete;
                    rejection = _media.Reassembler.Offer(message);
                    if (rejection != Rejection.None)
                    {
                        _rejected[(int)rejection]++;
                        break;
                    }

                    long complete = _media.Reassembler.Complete;
                    if (complete > before)
                    {
                        long receivedNs = Nanoseconds.FromTicks(now, clock.Frequency);
                        Timeline.Completed(
                            message.FrameNumber,
                            receivedNs,
                            _estimator.TryEstimate(receivedNs, out OffsetEstimate estimate) ? estimate : null
                        );
                        Volatile.Write(ref _framesCompleted, complete);
                    }

                    if (!steadyFromTaken && complete >= SteadyFrom)
                    {
                        steadyFromTaken = true;
                        completedAtSteadyFrom = GC.GetAllocatedBytesForCurrentThread();
                    }
                    else if (steadyFromTaken && complete >= SteadyTo && ReceiveSteadyAllocatedBytes is null)
                    {
                        Volatile.Write(ref _steadyAllocatedBytes, GC.GetAllocatedBytesForCurrentThread() - completedAtSteadyFrom);
                    }

                    break;

                case MessageType.Timing:
                    Heard(now);
                    if (message.FrameNumber >= requested.Frames)
                    {
                        _rejected[(int)Rejection.FrameNumber]++;
                        break;
                    }

                    Timeline.HostInstants(
                        message.FrameNumber,
                        (long)message.CaptureNs,
                        (long)message.EncodedNs,
                        (long)message.SentNs
                    );
                    break;

                case MessageType.ProbeReply:
                    Heard(now);
                    if (FirstReply(message.ProbeSequence))
                    {
                        long t4 = Nanoseconds.FromTicks(now, clock.Frequency);
                        _estimator.Add((long)message.T1, (long)message.T2, (long)message.T3, t4);
                        _probesAnswered++;
                        _minRoundTripNs = Math.Min(
                            _minRoundTripNs,
                            (t4 - (long)message.T1) - ((long)message.T3 - (long)message.T2)
                        );
                    }

                    break;

                case MessageType.End:
                    Heard(now);
                    End(now, message);
                    break;

                default:
                    break;
            }
        }
    }

    // The first End closes the stream and is answered with Bye; each further End within 500 ms gets a Bye too.
    private void End(long now, in SkeletonMessage end)
    {
        long first = Volatile.Read(ref _firstEndAt);
        if (first < 0)
        {
            _framesSent = end.FramesSent;
            _ringDrops = end.RingDrops;
            _encodeFailures = end.EncodeFailures;
            _workerEnd = end.End;
            _media.Reassembler.End();
            Volatile.Write(ref _firstEndAt, now);
        }
        else if (now >= first + clock.Frequency / 2)
        {
            return;
        }

        int n = SkeletonWriter.WriteBye(_replyBuffer, _session);
        socket.Send(_replyBuffer.AsSpan(0, n), _host);
    }

    private void Heard(long now) => Volatile.Write(ref _lastHeard, now);

    // A sliding window over the last 64 sequences: a reply older than that is too old for the estimate anyway.
    private bool FirstReply(uint sequence)
    {
        if (sequence == 0 || sequence > Volatile.Read(ref _publishedProbe))
        {
            return false;
        }

        if (sequence > _highestReply)
        {
            uint shift = sequence - _highestReply;
            _seenReplies = shift >= 64 ? 1UL : (_seenReplies << (int)shift) | 1UL;
            _highestReply = sequence;
            return true;
        }

        uint age = _highestReply - sequence;
        if (age >= 64 || (_seenReplies & (1UL << (int)age)) != 0)
        {
            return false;
        }

        _seenReplies |= 1UL << (int)age;
        return true;
    }

    // The decode and present path (spec sections 4 and 8). The reassembler hands it each complete frame on the receive
    // thread; one dedicated present thread takes the refreshes.
    private sealed class MediaPath : IFrameSink
    {
        private const int LossesInARow = 3;
        private static readonly TimeSpan RefreshSlice = TimeSpan.FromMilliseconds(250);

        private readonly IFrameSink _sink;
        private readonly Func<IVideoDecoder> _decoders;
        private readonly Func<IFramePresenter> _presenters;
        private readonly VideoFormat _format;
        private readonly int _refreshHz;
        private readonly IMonotonicClock _clock;

        // Taken by Submit on the receive thread, by the present thread when it replaces the presenter or drains, and by
        // Close on the thread that finishes the session.
        private readonly Lock _presentLock = new();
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
            Reassembler = new Reassembler(requested.Frames, requested.FrameBytes, this);
        }

        public FrameTimeline Timeline { get; }

        public Reassembler Reassembler { get; }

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

        // Called once the receive thread has stopped: no Submit follows.
        public void Finish()
        {
            _draining = true;
            _thread?.Join();
            Close();
        }

        public bool Frame(uint frameNumber, ReadOnlySpan<byte> bytes)
        {
            if (!_sink.Frame(frameNumber, bytes))
            {
                Timeline.DecodeFailed(frameNumber);
                return false;
            }

            if (!_decoding || _decoder is null)
            {
                Timeline.DecodeFailed(frameNumber);
                return true;
            }

            CodecStatus status = _decoder.Decode(frameNumber, bytes, out DecodedFrame decoded);
            if (status != CodecStatus.Ok)
            {
                Timeline.DecodeFailed(frameNumber);
                if (status == CodecStatus.DeviceLost)
                {
                    ReplaceDecoder();
                }

                return true;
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

            return true;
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

        // On the receive thread. Frames already submitted stay valid: their surfaces belong to the family.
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
}
