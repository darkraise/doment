using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.TestStream;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Protocol.Media;
using Doment.Protocol.Secure;

namespace Doment.Client;

// One session in the media format (spec sections 2 to 7). The receive thread opens and parses what the host sends and
// feeds the transport and the control stream; the main thread takes decodable frames to the decoder and sends
// everything the client sends. Both cores are single-threaded, so every call to them is made under one monitor.
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001",
    Justification = "Run creates the handshake, keys and sealer and disposes them and the wake event before it returns."
)]
internal sealed class MediaClient(
    IDatagramSocket socket,
    IPEndPoint host,
    StreamParameters requested,
    MediaPath media,
    PresentOptions present,
    IMonotonicClock clock,
    TimeSpan timeout,
    ClientSecurity security
)
{
    private const int Hellos = 25;
    private const int EstimatorSamples = 64;
    private const int KeyFrameFactor = 4;
    private const int RecordHeaderBytes = 3;
    private const int AnswerSeconds = 5;
    private const int MaxWaitMilliseconds = 5;
    private const byte VideoChannel = 2;
    private const int TrafficClassDscp = 34;
    private const byte ClosedReason = 1;
    private static readonly TimeSpan ReceiveSlice = TimeSpan.FromMilliseconds(20);

    private readonly SocketAddress _host = host.Serialize();

    // Guards the transport, the control stream and the offset estimator. A monitor: a Lock allocates at its first
    // contended entry.
    private readonly object _gate = new();
    private readonly ClientTransport _transport = new(
        new ClientTransportSettings(requested, clock.Frequency, FrameBytes(requested))
    );
    private readonly ControlStream _control = new(clock.Frequency);
    private readonly ClockOffsetEstimator _estimator = new(EstimatorSamples);

    // Set by the receive thread when the main thread may have something to do before its next timer.
    private readonly ManualResetEventSlim _wake = new(false);
    private readonly long[] _rejected = new long[(int)MediaRejection.TimingOutcome + 1];
    private readonly byte[] _receiveBuffer = new byte[SecureLimits.MaxDatagram * 2];
    private readonly byte[] _plaintext = new byte[SecureLimits.MaxDatagram];
    private readonly byte[] _record = new byte[MediaLimits.MaxPlaintext];
    private readonly byte[] _out = new byte[MediaLimits.MaxPlaintext];
    private readonly byte[] _sealed = new byte[SecureLimits.MaxDatagram];

    // The main thread's copy of the frame it decodes: the transport may give a taken frame's buffer to a later frame.
    private readonly byte[] _frame = new byte[FrameBytes(requested)];
    private volatile bool _stopReceiving;
    private volatile bool _started;
    private volatile bool _accepted;
    private volatile bool _sealedHeard;
    private volatile bool _refused;
    private int _busy;
    private long _lastHeard;
    private long _lastSent;
    private long _firstEndAt = -1;
    private uint _framesSent;
    private uint _ringDrops;
    private uint _encodeFailures;
    private uint _congestionSkips;
    private EndReason? _workerEnd;
    private long _acceptMismatch;
    private long _busyReason;
    private long _endReason;
    private long _probesSent;
    private long _probesAnswered;
    private long _minRoundTripNs = long.MaxValue;
    private uint _publishedProbe;
    private uint _highestReply;
    private ulong _seenReplies;
    private long _receiveSteadyAllocatedBytes = -1;
    private long _mainSteadyAllocatedBytes = -1;
    private long _framesCompleted;
    private long _complete;
    private ClientHandshake? _handshake;
    private SessionKeys? _keys;
    private RecordSealer? _sealer;
    private byte[]? _clientFinish;
    private bool _untrusted;
    private string? _untrustedKey;
    private bool _helloRefused;
    private bool _noCommonSuite;
    private string? _keyFailure;
    private long _hostHellosDropped;
    private long _sealedDropped;

    // The UDP ClientHello and its resend state.
    private readonly byte[] _hello = new byte[SecureLimits.MaxDatagram];
    private int _helloLength;
    private int _attempts;
    private long _nextHello = long.MaxValue;
    private bool _retried;

    // Set by the handshake when TCP carries the session: the connection, the wait for its records, and the UDP
    // handshake that lost the race while it can still complete.
    private IStreamConnection? _stream;
    private IReadinessWait? _readiness;
    private ClientHandshake? _udpLoser;
    private volatile bool _carrierClosed;

    public ClientTransportChoice Transport { get; init; }

    public Func<CancellationToken, IStreamConnection?>? OpenTcp { get; init; }

    public IReadinessWait? Readiness { get; init; }

    public TextWriter? Log { get; init; }

    private enum Handshaken
    {
        Accepted,
        NoAnswer,
        Untrusted,
        KeyFailed,
        Stopped,
    }

    public long? MainSteadyAllocatedBytes => Volatile.Read(ref _mainSteadyAllocatedBytes) is >= 0 and var bytes ? bytes : null;

    public long? ReceiveSteadyAllocatedBytes =>
        Volatile.Read(ref _receiveSteadyAllocatedBytes) is >= 0 and var bytes ? bytes : null;

    public long HostHellosDropped => Volatile.Read(ref _hostHellosDropped);

    public long SealedDropped => Volatile.Read(ref _sealedDropped);

    // The socket stays open: it belongs to the caller.
    public ClientResult Run(CancellationToken interrupt)
    {
        try
        {
            return RunSession(interrupt);
        }
        finally
        {
            _sealer?.Dispose();
            _keys?.Dispose();
            _handshake?.Dispose();
            _udpLoser?.Dispose();
            _stream?.Dispose();
            _wake.Dispose();
        }
    }

    // A key frame at the requested maximum bitrate and frame rate, the size the host gives its own frame buffers. A
    // grant equals the request, so the buffers exist before the first Media packet can arrive.
    private static int FrameBytes(StreamParameters parameters) =>
        (int)
            Math.Clamp(
                KeyFrameFactor * ((long)parameters.MaxBitrateKbps * 125 / Math.Max(parameters.FramesPerSecond, (ushort)1)),
                1,
                MediaLimits.MaxFrameBytes
            );

    private ClientResult RunSession(CancellationToken interrupt)
    {
        if (!media.Start())
        {
            return Result(noAnswer: false, ended: false);
        }

        long frequency = clock.Frequency;
        long finishInterval = frequency / 5;
        long probeInterval = frequency / 5;
        long stall = 3 * frequency;
        long deadline = clock.Now + (long)(timeout.TotalSeconds * frequency);

        Handshaken handshaken;
        try
        {
            handshaken = Handshake(deadline, interrupt);
        }
        catch
        {
            media.Finish();
            throw;
        }

        if (handshaken != Handshaken.Accepted)
        {
            media.Finish();
            return Result(noAnswer: handshaken == Handshaken.NoAnswer, ended: false);
        }

        _sealer = _keys!.Send.NewSealer();
        IStreamConnection? stream = _stream;
        if (stream is null)
        {
            socket.Send(_clientFinish, _host);
        }
        else
        {
            stream.Send(_clientFinish, reserved: true);
            IStreamConnection[] streams = [stream];
            _readiness = Readiness ?? new SocketReadiness(socket, null, () => streams);
        }

        TrafficClassStatus marked = stream?.SetTrafficClass(TrafficClassDscp) ?? socket.SetTrafficClass(TrafficClassDscp);
        if (Log is { } log)
        {
            log.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"session {_keys.ConnectionId:x8} transport {(stream is null ? "udp" : "tcp")}"
                )
            );
            log.WriteLine(
                marked == TrafficClassStatus.Marked
                    ? string.Create(CultureInfo.InvariantCulture, $"dscp {TrafficClassDscp}")
                    : "dscp off " + (marked == TrafficClassStatus.Failed ? "failed" : "unsupported")
            );
        }

        int request = MediaWriter.WriteRecord(_out, RecordKind.StreamRequest, requested);
        lock (_gate)
        {
            _control.Enqueue(RecordKind.StreamRequest, _out.AsSpan(RecordHeaderBytes, request - RecordHeaderBytes));
        }

        long requestedAt = clock.Now;
        Volatile.Write(ref _lastHeard, requestedAt);
        _lastSent = requestedAt;
        long nextFinish = requestedAt + finishInterval;
        int finishes = 1;
        long nextProbe = long.MaxValue;
        uint probes = 0;
        var receiver = new Thread(stream is null ? Receive : ReceiveStream)
        {
            IsBackground = true,
            Name = "doment-client-receive",
        };
        // Started here, on the thread that decodes, before any frame can arrive: a frame may come before the accept
        // record. The requested rate is the granted one, since Record refuses an accept whose parameters differ.
        media.StartSink(requested.FramesPerSecond);
        receiver.Start();
        media.StartPresenting();

        bool noAnswer = false;
        try
        {
            long allocatedAtSteadyFrom = -1;
            while (true)
            {
                _wake.Reset();
                long now = clock.Now;
                if (
                    interrupt.IsCancellationRequested
                    || Volatile.Read(ref _busy) != 0
                    || _refused
                    || _carrierClosed
                    || now >= deadline
                    || Volatile.Read(ref _firstEndAt) >= 0
                )
                {
                    break;
                }

                if (!_started)
                {
                    // ClientFinish goes again until the host's first sealed datagram (device-identity spec section 6).
                    // Over TCP it cannot be lost.
                    if (stream is null && !_sealedHeard && now >= nextFinish && finishes < Hellos)
                    {
                        socket.Send(_clientFinish!, _host);
                        finishes++;
                        nextFinish += finishInterval;
                    }

                    if (now - requestedAt >= AnswerSeconds * frequency)
                    {
                        noAnswer = true;
                        break;
                    }
                }
                else
                {
                    if (nextProbe == long.MaxValue)
                    {
                        nextProbe = now;
                    }

                    if (now >= nextProbe)
                    {
                        // Published before t1 is taken, so a reply that beats the send is still accepted.
                        Volatile.Write(ref _publishedProbe, ++probes);
                        _probesSent++;
                        long t1 = Nanoseconds.FromTicks(clock.Now, frequency);
                        Send(MediaWriter.WriteProbe(_out, probes, t1), now);
                        nextProbe += probeInterval;
                    }

                    if (now - Volatile.Read(ref _lastHeard) >= stall)
                    {
                        break;
                    }
                }

                bool worked = Pump(now);

                // Read at this thread's first iteration after the session's 100th and 1,100th complete frame.
                if (Volatile.Read(ref _mainSteadyAllocatedBytes) < 0)
                {
                    if (allocatedAtSteadyFrom < 0 && _complete >= MediaPath.SteadyFrom)
                    {
                        allocatedAtSteadyFrom = GC.GetAllocatedBytesForCurrentThread();
                    }
                    else if (allocatedAtSteadyFrom >= 0 && _complete >= MediaPath.SteadyTo)
                    {
                        Volatile.Write(
                            ref _mainSteadyAllocatedBytes,
                            GC.GetAllocatedBytesForCurrentThread() - allocatedAtSteadyFrom
                        );
                    }
                }

                Wait(worked, now);
            }

            if (_started && Volatile.Read(ref _busy) == 0 && !_refused && !_carrierClosed)
            {
                SayBye();
            }

            // The receiver stops first, so that what it handles is either in the result or never seen.
            _stopReceiving = true;
            receiver.Join();
            SettleEnd();
        }
        finally
        {
            // On a throw, this still stops both threads and releases the decoder and presenter.
            _stopReceiving = true;
            receiver.Join();
            media.Finish();
        }

        return Result(noAnswer, ended: Volatile.Read(ref _firstEndAt) >= 0);
    }

    // Bye once on the control stream; the session is over when the host acknowledged it or after 1 s (spec section 7).
    // Frames that are still on their way to the decoder are taken meanwhile.
    private void SayBye()
    {
        bool queued;
        lock (_gate)
        {
            queued = _control.Enqueue(RecordKind.Bye, default);
        }

        long until = clock.Now + clock.Frequency;
        while (queued)
        {
            _wake.Reset();
            long now = clock.Now;
            bool worked = Pump(now);
            bool acknowledged;
            lock (_gate)
            {
                acknowledged = _control.AllAcknowledged;
            }

            if (acknowledged || now >= until)
            {
                return;
            }

            Wait(worked, now);
        }
    }

    // After the receive thread has stopped, nothing more arrives: a frame still incomplete is lost in the network
    // (the newest one's loss timer never starts), the frames that waited for it are undecodable, and a frame whose
    // last packet came in after this thread's last pass goes to the decoder.
    private void SettleEnd()
    {
        long now = clock.Now;
        lock (_gate)
        {
            _transport.EndOfStream(now);
        }

        TakeFrames(now);
    }

    // Frames to the decoder, then what the transport and the control stream have to send, then a Keepalive when
    // nothing went out for 500 ms. True when anything was done.
    private bool Pump(long now)
    {
        bool worked = TakeFrames(now);
        while (true)
        {
            int length;
            lock (_gate)
            {
                if (!_transport.TryNextOutgoing(now, _out, out length))
                {
                    break;
                }
            }

            Send(length, now);
            worked = true;
        }

        while (true)
        {
            int length;
            lock (_gate)
            {
                if (!_control.TryWrite(now, _out, out length))
                {
                    break;
                }
            }

            Send(length, now, reserved: true);
            worked = true;
        }

        if (now - _lastSent >= clock.Frequency / 2)
        {
            Send(MediaWriter.WriteKeepalive(_out), now);
        }

        return worked;
    }

    private bool TakeFrames(long now)
    {
        bool any = false;
        while (true)
        {
            uint number;
            int length;
            long receivedNs = Nanoseconds.FromTicks(now, clock.Frequency);
            OffsetEstimate? estimate;
            lock (_gate)
            {
                _transport.Advance(now);
                if (!_transport.TryTakeFrame(out AssembledFrame frame))
                {
                    return any;
                }

                number = frame.Frame;
                length = frame.Bytes.Length;
                frame.Bytes.CopyTo(_frame);
                _transport.Release(number);
                estimate = _estimator.TryEstimate(receivedNs, out OffsetEstimate value) ? value : null;
            }

            any = true;
            media.Timeline.Completed(number, receivedNs, estimate);
            Volatile.Write(ref _framesCompleted, ++_complete);
            FrameOutcome outcome = media.Decode(number, _frame.AsSpan(0, length));

            now = clock.Now;
            lock (_gate)
            {
                if (outcome == FrameOutcome.Decoded)
                {
                    _transport.Decoded(number);
                }
                else
                {
                    _transport.DecodeFailed(number, now);
                }
            }
        }
    }

    // Until the receive thread has something for this thread, the cores' next timer, or 5 ms, whichever is first; at
    // least 1 ms when the last pass did nothing, so an overdue timer that produces nothing cannot spin the thread.
    private void Wait(bool worked, long now)
    {
        if (worked)
        {
            return;
        }

        long due;
        lock (_gate)
        {
            due = Math.Min(_transport.NextDue, _control.NextDue);
        }

        long milliseconds = due <= now ? 1 : Math.Clamp((due - now) * 1000 / clock.Frequency, 1, MaxWaitMilliseconds);
        _wake.Wait((int)milliseconds);
    }

    // On the main thread only: the plaintext is in _out. Over TCP only a Control datagram may use the send buffer's
    // reserved room; anything else that finds the buffer full is dropped (spec section 8).
    private void Send(int length, long now, bool reserved = false)
    {
        Debug.Assert(length <= MediaLimits.MaxPlaintext, "a sealed plaintext is at most 1,168 bytes");
        int sealedLength = _sealer!.Seal(_keys!.ConnectionId, _out.AsSpan(0, length), _sealed);
        if (_stream is { } stream)
        {
            stream.Send(_sealed.AsSpan(0, sealedLength), reserved);
        }
        else
        {
            socket.Send(_sealed.AsSpan(0, sealedLength), _host);
        }

        _lastSent = now;
    }

    private ClientResult Result(bool noAnswer, bool ended)
    {
        var rejected = new List<KeyValuePair<string, long>>();
        for (int i = 1; i < _rejected.Length; i++)
        {
            if (_rejected[i] > 0)
            {
                rejected.Add(new KeyValuePair<string, long>(((MediaRejection)i).Identifier(), _rejected[i]));
            }
        }

        // What the transport dropped after the parser took it (spec section 12).
        if (_transport.MediaInconsistent > 0)
        {
            rejected.Add(new KeyValuePair<string, long>("media-inconsistent", _transport.MediaInconsistent));
        }

        if (_transport.MediaStale > 0)
        {
            rejected.Add(new KeyValuePair<string, long>("media-stale", _transport.MediaStale));
        }

        if (_acceptMismatch > 0)
        {
            rejected.Add(new KeyValuePair<string, long>("accept-mismatch", _acceptMismatch));
        }

        if (_busyReason > 0)
        {
            rejected.Add(new KeyValuePair<string, long>("busy-reason", _busyReason));
        }

        if (_endReason > 0)
        {
            rejected.Add(new KeyValuePair<string, long>("end-reason", _endReason));
        }

        uint session = _keys?.ConnectionId ?? 0;
        BusyReason? busy = _busy == 0 ? null : (BusyReason)_busy;
        string? failure = media.Failure ?? _keyFailure;
        long referenceLost = _transport.ReferenceLost;
        EndCounts? end = _workerEnd is { } reason
            ? new EndCounts(_framesSent, _ringDrops, _encodeFailures, reason) { CongestionSkips = _congestionSkips }
            : null;
        TimelineSummary timeline = media.Timeline.Summarize(end, requested.Frames, referenceLost);
        SinkRefusal? firstRefusal = media.FirstRefusal;
        if (firstRefusal is { } refusal)
        {
            Log?.Write(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"sink refused frame {refusal.Frame} {refusal.Rule} expected {refusal.Expected} actual {refusal.Actual}\n"
                )
            );
        }

        int exitCode =
            failure is not null ? 6
            : noAnswer && !ended ? 4
            : _untrusted ? 7
            : _refused ? 8
            : busy is not null ? 5
            : !ended ? 3
            : timeline.Corrupt + timeline.OrderBroken + timeline.TimingBroken + timeline.CaptureMismatch > 0 ? 1
            : 0;
        var report = new HarnessReportModel
        {
            Session = session,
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
            Timeline = timeline,
            Transport = _stream is null ? "udp" : "tcp",
            KeyFrames = _transport.KeyFrames,
            RecoveryFrames = _transport.RecoveryFrames,
            FecRecoveredFrames = _transport.FecRecoveredFrames,
            ReferenceLost = referenceLost,
            CongestionSkips = _congestionSkips,
            FirstRefusal = firstRefusal,
        };
        return new ClientResult(
            session,
            host.ToString(),
            requested.Frames,
            _accepted,
            _complete,
            _transport.LostInNetwork,
            0,
            requested.Frames - _complete - _transport.LostInNetwork,
            timeline.Corrupt,
            0,
            _ringDrops,
            rejected,
            ended,
            exitCode,
            busy,
            report,
            failure,
            _untrustedKey,
            _noCommonSuite,
            report.Transport,
            report.KeyFrames,
            report.RecoveryFrames,
            report.FecRecoveredFrames,
            report.ReferenceLost,
            report.CongestionSkips
        );
    }

    // Device-identity spec section 6 and media transport spec section 8, on the main thread before the receive thread
    // starts. Over UDP: ClientHello every 200 ms at most 25 times, HelloRefused ignored until the attempts run out,
    // the first Retry only (its attempts not reset), the first HostHello that opens and verifies accepted, one that
    // does not open dropped and counted. Auto opens TCP when 500 ms brought no HostHello and sends a ClientHello of
    // its own there; from then on both handshakes are looked at every 10 ms and the first to complete wins, UDP when
    // both completed since the last look. Tcp sends no datagram and gives up after the 5 s the UDP attempts take.
    private Handshaken Handshake(long deadline, CancellationToken interrupt)
    {
        if (Transport != ClientTransportChoice.Udp && OpenTcp is null)
        {
            throw new InvalidOperationException("the tcp and auto transports need OpenTcp");
        }

        long interval = clock.Frequency / 5;
        long check = clock.Frequency / 100;
        long start = clock.Now;
        var from = new SocketAddress(_host.Family);
        ClientHandshake? udp = null;
        ClientHandshake? tcp = null;
        IStreamConnection? stream = null;
        long openAt = Transport switch
        {
            ClientTransportChoice.Tcp => start,
            ClientTransportChoice.Auto => start + clock.Frequency / 2,
            _ => long.MaxValue,
        };
        long nextCheck = long.MaxValue;
        try
        {
            if (Transport != ClientTransportChoice.Tcp)
            {
                udp = new ClientHandshake(security.Key, security.HostKey);
                _helloLength = udp.WriteClientHello(_hello, default);
                socket.Send(_hello.AsSpan(0, _helloLength), _host);
                _attempts = 1;
                _nextHello = start + interval;
            }

            while (true)
            {
                long now = clock.Now;
                if (interrupt.IsCancellationRequested || now >= deadline)
                {
                    return Handshaken.Stopped;
                }

                if (now >= openAt)
                {
                    // Called on this thread, which sends no ClientHello and reads nothing until the call returns. The
                    // resends that fell due meanwhile are neither sent late nor counted: one goes out when the call
                    // is back and UDP is looked at right after it, so a HostHello that arrived during the call still
                    // wins. The host drops a handshake 5 s after its first ClientHello: a connect that blocks longer
                    // than about 4 s leaves that HostHello without a host to finish with.
                    openAt = long.MaxValue;
                    stream = OpenTcp!(interrupt);
                    long opened = clock.Now;
                    if (udp is not null && _nextHello < opened)
                    {
                        _nextHello = opened;
                    }

                    if (stream is not null)
                    {
                        tcp = new ClientHandshake(security.Key, security.HostKey);
                        var hello = new byte[SecureLimits.MaxDatagram];
                        int length = tcp.WriteClientHello(hello, default);
                        stream.Send(hello.AsSpan(0, length), reserved: true);
                        nextCheck = opened;
                    }

                    continue;
                }

                if (now >= _nextHello)
                {
                    if (_attempts == Hellos)
                    {
                        _noCommonSuite = _helloRefused;
                        return Handshaken.NoAnswer;
                    }

                    socket.Send(_hello.AsSpan(0, _helloLength), _host);
                    _attempts++;
                    _nextHello += interval;
                    continue;
                }

                if (udp is null && (stream is null || now - start >= Hellos * interval))
                {
                    _noCommonSuite = _helloRefused;
                    return Handshaken.NoAnswer;
                }

                Handshaken? done = null;
                if (stream is null)
                {
                    long until = Math.Min(Math.Min(_nextHello, deadline), openAt);
                    TimeSpan wait = TimeSpan.FromSeconds((double)(until - now) / clock.Frequency);
                    if (
                        socket.TryReceive(_receiveBuffer, from, wait < ReceiveSlice ? wait : ReceiveSlice, out int length)
                        && from.Equals(_host)
                    )
                    {
                        done = Answer(udp!, _receiveBuffer.AsSpan(0, length), overUdp: true, now);
                    }
                }
                else if (now < nextCheck)
                {
                    clock.WaitUntil(Math.Min(nextCheck, Math.Min(_nextHello, deadline)), interrupt);
                }
                else
                {
                    nextCheck += check;
                    while (
                        udp is not null && done is null && socket.TryReceive(_receiveBuffer, from, TimeSpan.Zero, out int length)
                    )
                    {
                        if (from.Equals(_host))
                        {
                            done = Answer(udp, _receiveBuffer.AsSpan(0, length), overUdp: true, now);
                        }
                    }

                    // UDP is looked at first and wins when it completed; TCP only otherwise.
                    while (done is null)
                    {
                        StreamReceive received = stream.TryReceive(_receiveBuffer, out int length);
                        if (received == StreamReceive.Record)
                        {
                            done = Answer(tcp!, _receiveBuffer.AsSpan(0, length), overUdp: false, now);
                            if (done == Handshaken.Accepted)
                            {
                                _stream = stream;
                                _udpLoser = udp;
                            }
                        }
                        else
                        {
                            if (received == StreamReceive.Closed)
                            {
                                stream.Dispose();
                                stream = null;
                                nextCheck = long.MaxValue;
                            }

                            break;
                        }
                    }
                }

                if (done is { } result)
                {
                    return result;
                }
            }
        }
        finally
        {
            if (udp is not null && !ReferenceEquals(udp, _handshake) && !ReferenceEquals(udp, _udpLoser))
            {
                udp.Dispose();
            }

            if (tcp is not null && !ReferenceEquals(tcp, _handshake))
            {
                tcp.Dispose();
            }

            if (stream is not null && !ReferenceEquals(stream, _stream))
            {
                stream.Dispose();
            }
        }
    }

    // One handshake datagram from the host. Null while that handshake stays open; Accepted leaves its keys and its
    // ClientFinish in the fields.
    private Handshaken? Answer(ClientHandshake handshake, ReadOnlySpan<byte> datagram, bool overUdp, long now)
    {
        if (SecureParser.Parse(datagram, out SecureMessage message) != SecureRejection.None)
        {
            return null;
        }

        switch (message.Type)
        {
            case SecureType.HelloRefused:
                _helloRefused = true;
                return null;

            // The host sends no Retry over TCP.
            case SecureType.Retry when overUdp && !_retried:
                _retried = true;
                _helloLength = handshake.WriteClientHello(_hello, message.Token);
                if (_attempts < Hellos)
                {
                    socket.Send(_hello.AsSpan(0, _helloLength), _host);
                    _attempts++;
                    _nextHello = now + (clock.Frequency / 5);
                }

                return null;

            case SecureType.HostHello:
                var finish = new byte[SecureLimits.MaxDatagram];
                switch (handshake.OnHostHello(datagram, finish, out int finishLength, out DeviceId received))
                {
                    case HostHelloResult.Accepted:
                        _handshake = handshake;
                        _keys = handshake.Keys;
                        _clientFinish = finish[..finishLength];
                        return Handshaken.Accepted;

                    case HostHelloResult.Untrusted
                    or HostHelloResult.BadSignature:
                        _untrusted = true;
                        _untrustedKey = received == default ? null : received.Display;
                        return Handshaken.Untrusted;

                    case HostHelloResult.SignFailed:
                        _keyFailure = "key Failed";
                        return Handshaken.KeyFailed;

                    default:
                        _hostHellosDropped++;
                        return null;
                }

            default:
                return null;
        }
    }

    // After TCP won the race the UDP handshake can still complete at the host. The first HostHello that completes it
    // here is answered with ClientFinish and one Closed, so the host frees that connection at once (spec section 8).
    private void LoserDatagram(ReadOnlySpan<byte> datagram)
    {
        if (
            _udpLoser is not { } loser
            || SecureParser.Parse(datagram, out SecureMessage message) != SecureRejection.None
            || message.Type != SecureType.HostHello
        )
        {
            return;
        }

        var finish = new byte[SecureLimits.MaxDatagram];
        if (loser.OnHostHello(datagram, finish, out int finishLength, out _) != HostHelloResult.Accepted)
        {
            return;
        }

        socket.Send(finish.AsSpan(0, finishLength), _host);
        using (SessionKeys keys = loser.Keys)
        using (RecordSealer sealer = keys.Send.NewSealer())
        {
            var closed = new byte[SecureLimits.MaxDatagram];
            int length = SecureWriter.WriteClosed(finish, ClosedReason);
            int sealedLength = sealer.Seal(keys.ConnectionId, finish.AsSpan(0, length), closed);
            socket.Send(closed.AsSpan(0, sealedLength), _host);
        }

        _udpLoser = null;
        loser.Dispose();
    }

    // Opens a datagram after the handshake into _plaintext. A HandshakeRefused that opens refuses the connection;
    // everything else that does not open is dropped and counted.
    private bool Unseal(ReadOnlySpan<byte> datagram, out int length)
    {
        if (_keys!.Receive.Open(datagram, _plaintext, out length) == OpenStatus.Opened)
        {
            _sealedHeard = true;
            return true;
        }

        if (SecureParser.Parse(datagram, out SecureMessage message) == SecureRejection.None)
        {
            if (message.Type == SecureType.HandshakeRefused && _handshake!.OpenRefused(datagram, out _))
            {
                _refused = true;
                _wake.Set();
                return false;
            }

            if (message.Type == SecureType.HostHello)
            {
                _hostHellosDropped++;
                return false;
            }
        }

        _sealedDropped++;
        return false;
    }

    private void Receive()
    {
        var from = new SocketAddress(_host.Family);
        long allocatedAtSteadyFrom = -1;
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

            Handle(_receiveBuffer.AsSpan(0, length), now);
            if (Volatile.Read(ref _receiveSteadyAllocatedBytes) < 0)
            {
                long completed = Volatile.Read(ref _framesCompleted);
                if (allocatedAtSteadyFrom < 0 && completed >= MediaPath.SteadyFrom)
                {
                    allocatedAtSteadyFrom = GC.GetAllocatedBytesForCurrentThread();
                }
                else if (allocatedAtSteadyFrom >= 0 && completed >= MediaPath.SteadyTo)
                {
                    Volatile.Write(
                        ref _receiveSteadyAllocatedBytes,
                        GC.GetAllocatedBytesForCurrentThread() - allocatedAtSteadyFrom
                    );
                }
            }
        }
    }

    // Over TCP: records as they come, and between them the datagrams the UDP socket still gets (the handshake that
    // lost the race). The connection closing ends the session.
    private void ReceiveStream()
    {
        IStreamConnection stream = _stream!;
        var from = new SocketAddress(_host.Family);
        while (!_stopReceiving)
        {
            StreamReceive received = stream.TryReceive(_receiveBuffer, out int length);
            if (received == StreamReceive.Record)
            {
                Handle(_receiveBuffer.AsSpan(0, length), clock.Now);
                continue;
            }

            if (received == StreamReceive.Closed)
            {
                _carrierClosed = true;
                _wake.Set();
                return;
            }

            while (socket.TryReceive(_receiveBuffer, from, TimeSpan.Zero, out length))
            {
                if (from.Equals(_host))
                {
                    LoserDatagram(_receiveBuffer.AsSpan(0, length));
                }
            }

            _readiness!.Wait(ReceiveSlice, CancellationToken.None);
        }
    }

    // One datagram or record from the host after the handshake.
    private void Handle(ReadOnlySpan<byte> datagram, long now)
    {
        if (!Unseal(datagram, out int opened))
        {
            return;
        }

        // Any opened datagram from the host counts as liveness (spec section 7).
        Volatile.Write(ref _lastHeard, now);
        ReadOnlySpan<byte> plaintext = _plaintext.AsSpan(0, opened);
        MediaRejection rejection = MediaParser.Parse(plaintext, out MediaMessage message);
        if (rejection != MediaRejection.None)
        {
            Unparsed(rejection, plaintext);
            return;
        }

        // The packet number is the transport sequence number Feedback names (spec section 2).
        ulong packet = BinaryPrimitives.ReadUInt64BigEndian(datagram[(SecureLimits.SealedHeaderBytes - sizeof(ulong))..]);
        switch (message.Type)
        {
            case MediaType.Media:
                lock (_gate)
                {
                    _transport.OnMedia(message, packet, now);
                }

                _wake.Set();
                break;

            case MediaType.Timing:
                lock (_gate)
                {
                    _transport.Arrived(packet, now);
                    _transport.OnTiming(message, now);
                }

                if (message.Outcome == TimingOutcome.Sent)
                {
                    media.Timeline.HostInstants(message.Frame, message.CaptureNs, message.EncodedNs, message.SentNs);
                }

                _wake.Set();
                break;

            case MediaType.ProbeReply:
                ProbeReply(message, packet, now);
                break;

            case MediaType.Control:
                Control(message, packet, now);
                _wake.Set();
                break;

            default:
                // The other types are the client's own: a host does not send them.
                _sealedDropped++;
                break;
        }
    }

    // Types 40 and 41 stay with the secure parser: an inner Closed, or a Denied for video, refuses the connection.
    private void Unparsed(MediaRejection rejection, ReadOnlySpan<byte> plaintext)
    {
        if (rejection != MediaRejection.Type || SecureParser.Parse(plaintext, out SecureMessage inner) != SecureRejection.None)
        {
            _rejected[(int)rejection]++;
            return;
        }

        if (inner.Type == SecureType.Closed || (inner.Type == SecureType.Denied && inner.Channel == VideoChannel))
        {
            _refused = true;
            _wake.Set();
            return;
        }

        _sealedDropped++;
    }

    private void ProbeReply(in MediaMessage reply, ulong packet, long now)
    {
        lock (_gate)
        {
            _transport.Arrived(packet, now);
            if (!FirstReply(reply.Sequence))
            {
                return;
            }

            long t4 = Nanoseconds.FromTicks(now, clock.Frequency);
            long roundTripNs = (t4 - reply.T1) - (reply.T3 - reply.T2);
            _estimator.Add(reply.T1, reply.T2, reply.T3, t4);
            _probesAnswered++;
            _minRoundTripNs = Math.Min(_minRoundTripNs, roundTripNs);
            if (roundTripNs > 0)
            {
                _control.OnRoundTrip((long)((Int128)roundTripNs * clock.Frequency / 1_000_000_000));
            }
        }
    }

    private void Control(in MediaMessage control, ulong packet, long now)
    {
        lock (_gate)
        {
            _transport.Arrived(packet, now);
            if (_control.OnControl(control, now) != ControlStatus.Ok)
            {
                // The parser has read the records, so only a datagram larger than a media plaintext gets here.
                _rejected[(int)MediaRejection.Length]++;
                return;
            }

            while (_control.TryTakeRecord(_record, out _, out int length))
            {
                var reader = new RecordReader(_record.AsSpan(0, length));
                MediaRejection rejection = reader.Next(out ControlRecord record, out bool done);
                if (rejection != MediaRejection.None || done)
                {
                    _rejected[(int)(rejection == MediaRejection.None ? MediaRejection.ControlRecordLength : rejection)]++;
                    continue;
                }

                Record(record, now);
            }
        }
    }

    private void Record(in ControlRecord record, long now)
    {
        switch (record.Kind)
        {
            case RecordKind.StreamAccept:
                if (record.Parameters != requested)
                {
                    _acceptMismatch++;
                    break;
                }

                _accepted = true;
                _started = true;
                break;

            // RecordReader hands the reason bytes on unchecked, and EndReason.Identifier throws outside its range, so a
            // reason no version-1 host sends is dropped here like any malformed record.
            case RecordKind.StreamBusy:
                if (record.Busy is < BusyReason.Busy or > BusyReason.CaptureUnavailable)
                {
                    _busyReason++;
                    break;
                }

                if (!_started)
                {
                    Interlocked.CompareExchange(ref _busy, (int)record.Busy, 0);
                }

                break;

            case RecordKind.StreamEnd:
                if (record.End is < EndReason.Done or > EndReason.ControlTimeout)
                {
                    _endReason++;
                    break;
                }

                if (Volatile.Read(ref _firstEndAt) < 0)
                {
                    _framesSent = record.FramesSent;
                    _ringDrops = record.RingDrops;
                    _encodeFailures = record.EncodeFailures;
                    _congestionSkips = record.CongestionSkips;
                    _workerEnd = record.End;
                    Volatile.Write(ref _firstEndAt, now);
                }

                break;

            default:
                // StreamRequest and Bye are the client's own records.
                _rejected[(int)MediaRejection.ControlRecordKind]++;
                break;
        }
    }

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
}
