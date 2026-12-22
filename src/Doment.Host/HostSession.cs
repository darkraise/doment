using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.ExceptionServices;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Transport;
using Doment.Core.Transport.Congestion;
using Doment.Protocol.Media;
using Doment.Protocol.Secure;
using Doment.Worker;

namespace Doment.Host;

// What a StreamEnd record reports.
internal readonly record struct StreamEnded(
    uint FramesSent,
    uint RingDrops,
    uint EncodeFailures,
    uint CongestionSkips,
    EndReason Reason
);

// One streaming session in the media format. Its sender thread is the only caller of the HostTransport once the
// thread has started: it takes leases and outcomes from the link, paces and seals every Media and Timing packet and
// passes encoder requests to the link. The endpoint's receive thread calls the public members; what the two threads
// hand each other goes through preallocated queues under one lock.
internal sealed class HostSession : IDisposable
{
    private const int SteadyFrom = 100;
    private const int SteadyTo = 1100;
    private const int KeyFrameFactor = 4;

    // Feedback arrives every 20 ms and the sender drains within a pacer wait or an idle take, so the queue holds a
    // few entries at most; more than this many means the sender has stopped.
    private const int PostedEntries = 128;

    // How long the sender waits for a lease with nothing to send, before it reads what the receive thread posted.
    private static readonly TimeSpan IdleTake = TimeSpan.FromMilliseconds(1);

    private readonly IMediaLink _link;
    private readonly IDatagramSocket _socket;
    private readonly IStreamConnection? _stream;
    private readonly IMonotonicClock _clock;
    private readonly IMediaThreadScheduling? _scheduling;
    private readonly HostTransport _transport;
    private readonly CancellationTokenSource _senderStop = new();
    private readonly Thread _sender;
    private readonly byte[] _plaintext = new byte[MediaLimits.MaxPlaintext];
    private readonly byte[] _sealed = new byte[SecureLimits.MaxDatagram];
    private readonly byte[] _taken = new byte[MediaLimits.MaxPlaintext];

    // A monitor, not a Lock: a Lock's first contended entry allocates its wait event on the waiting thread, which may
    // be in its steady state by then.
    private readonly object _gate = new();
    private readonly Posted[] _posted = new Posted[PostedEntries];
    private readonly byte[] _postedBytes = new byte[PostedEntries * MediaLimits.MaxPlaintext];
    private int _postedHead;
    private int _postedCount;
    private long _postsDropped;
    private bool _senderDone;
    private RateChange _rate;
    private bool _hasRate;
    private StreamEnded _ended;
    private bool _hasEnded;

    private int _framesSent;
    private int _priority;
    private int _workerReason;
    private bool _workerReported;
    private bool _halted;
    private int _streamClosed;
    private long _steadyAllocatedBytes = -1;
    private ExceptionDispatchInfo? _failure;

    public HostSession(
        HostConnection connection,
        StreamParameters granted,
        IMediaLink link,
        IDatagramSocket socket,
        IMonotonicClock clock,
        IMediaThreadScheduling? scheduling
    )
    {
        Connection = connection;
        Granted = granted;
        _link = link;
        _socket = socket;
        _stream = connection.Stream;
        _clock = clock;
        _scheduling = scheduling;
        _transport = new HostTransport(
            new HostTransportSettings(granted, ErrorCorrection: _stream is null, clock.Frequency, SlotBytes(granted))
        );
        _sender = new Thread(Send) { IsBackground = true, Name = "doment-host-sender" };
    }

    public static string Format(SocketAddress address)
    {
        var any = new IPEndPoint(
            address.Family == System.Net.Sockets.AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any,
            0
        );
        return any.Create(address).ToString() ?? string.Empty;
    }

    public HostConnection Connection { get; }

    public StreamParameters Granted { get; }

    // StreamEnd is on the control stream.
    public bool EndEnqueued { get; set; }

    // When the client had acknowledged everything up to StreamEnd, for the no-bye rule.
    public long? EndAcknowledgedAt { get; set; }

    // What ended the sender thread abnormally, for the receive thread to close the session and rethrow.
    public ExceptionDispatchInfo? Failure => Volatile.Read(ref _failure);

    // The TCP connection refused a Media or Timing record because it is closed.
    public bool StreamClosed => Volatile.Read(ref _streamClosed) == 1;

    // Published by the sender thread after each frame's Timing.
    public int FramesSent => Volatile.Read(ref _framesSent);

    public long? SenderSteadyAllocatedBytes => Volatile.Read(ref _steadyAllocatedBytes) is >= 0 and var bytes ? bytes : null;

    // What the sender thread's Raise returned; null before it ran and without a scheduling seam.
    public SchedulingResult? Priority =>
        Volatile.Read(ref _priority) switch
        {
            1 => SchedulingResult.Raised,
            2 => SchedulingResult.NotPermitted,
            _ => null,
        };

    // A key frame at the granted maximum bitrate and frame rate: the size of a ring slot and of the transport's.
    public static int SlotBytes(StreamParameters granted) =>
        (int)Math.Min(MediaLimits.MaxFrameBytes, KeyFrameFactor * ((long)granted.MaxBitrateKbps * 125 / granted.FramesPerSecond));

    // The transport's first request carries the encoder's target, which the link needs before it encodes a frame.
    public MediaStartStatus StartLink()
    {
        Requests(_clock.Now);
        return _link.Start(
            new CaptureFormat(Granted.Width, Granted.Height, Granted.FramesPerSecond),
            Granted.Frames,
            SlotBytes(Granted)
        );
    }

    public void Start() => _sender.Start();

    // A sealed datagram the receive thread sent on this connection: the sender thread records it in the send history.
    public void Sent(ulong packetNumber, int sealedBytes) => Post(packetNumber, sealedBytes, default);

    // A Feedback or Recover plaintext for the sender thread, which applies it after every send posted before it.
    public void Post(ReadOnlySpan<byte> plaintext) => Post(0, 0, plaintext);

    public bool TryTakeRateChange(out RateChange change)
    {
        lock (_gate)
        {
            change = _rate;
            bool had = _hasRate;
            _hasRate = false;
            return had;
        }
    }

    // What the sender thread reports once it has sent the link's last frame; true once.
    public bool TryTakeEnded(out StreamEnded ended)
    {
        lock (_gate)
        {
            ended = _ended;
            bool had = _hasEnded;
            _hasEnded = false;
            return had;
        }
    }

    public void ReportWorker(TextWriter log)
    {
        int reason = Volatile.Read(ref _workerReason);
        if (reason == 0 || _workerReported)
        {
            return;
        }

        _workerReported = true;
        if ((EndReason)reason != EndReason.Done)
        {
            LogWorker((EndReason)reason, log);
        }
    }

    // What a capture or an encoder threw in StartLink, when one did.
    public void ReportStart(TextWriter log)
    {
        if (_link.Failure is not null)
        {
            LogWorker(EndReason.Failed, log);
        }
    }

    // Stops the sender thread and the link. Returns the counts of a StreamEnd with reason stopped.
    public StreamEnded Halt()
    {
        if (!_halted)
        {
            _halted = true;
            _senderStop.Cancel();
            _sender.Join();

            _link.Stop();
            while (_link.Take(TimeSpan.Zero, CancellationToken.None, out RingLease lease) is RingTake.Lease or RingTake.Outcome)
            {
                _link.Release(lease);
            }

            if (Volatile.Read(ref _workerReason) == 0)
            {
                Volatile.Write(ref _workerReason, (int)(_link.EndReason ?? EndReason.Stopped));
            }
        }

        // The sender thread has ended, so its transport is read here.
        return Counts(EndReason.Stopped);
    }

    // The session's close line and what was rejected since the last one; Halt has run.
    public void Report(string end, Span<long> rejected, TextWriter log)
    {
        ReportWorker(log);
        long total = 0;
        foreach (long count in rejected)
        {
            total += count;
        }

        var worker = (EndReason)Volatile.Read(ref _workerReason);
        log.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"session {Connection.Id:x8} close peer {Connection.PeerText} frames {_transport.FramesSent} ringDrops {_link.RingDrops} encodeFailed {_link.EncodeFailures} recreated {_link.Recreations} rejected {total} end {end} worker {worker.Identifier()}"
            )
        );
        for (int i = 0; i < rejected.Length; i++)
        {
            if (rejected[i] > 0)
            {
                log.WriteLine(
                    string.Create(CultureInfo.InvariantCulture, $"rejected {((MediaRejection)i).Identifier()} {rejected[i]}")
                );
            }
        }

        rejected.Clear();
        long dropped;
        lock (_gate)
        {
            dropped = _postsDropped;
        }

        if (dropped > 0)
        {
            log.WriteLine(
                string.Create(CultureInfo.InvariantCulture, $"session {Connection.Id:x8} sender queue dropped {dropped}")
            );
        }
    }

    public void Dispose()
    {
        _link.Dispose();
        _senderStop.Dispose();
    }

    private void Post(ulong packetNumber, int sealedBytes, ReadOnlySpan<byte> plaintext)
    {
        long now = _clock.Now;
        lock (_gate)
        {
            // Nothing reads the queue once the sender has sent its last packet.
            if (_senderDone)
            {
                return;
            }

            if (_postedCount == PostedEntries || plaintext.Length > MediaLimits.MaxPlaintext)
            {
                _postsDropped++;
                return;
            }

            int slot = (_postedHead + _postedCount) % PostedEntries;
            _posted[slot] = new Posted(packetNumber, sealedBytes, now, plaintext.Length);
            plaintext.CopyTo(_postedBytes.AsSpan(slot * MediaLimits.MaxPlaintext));
            _postedCount++;
        }
    }

    private void LogWorker(EndReason reason, TextWriter log)
    {
        string failure = _link.Failure is { } text ? " " + text.ReplaceLineEndings(" ") : "";
        log.WriteLine($"worker {reason.Identifier()}{failure}");
    }

    private StreamEnded Counts(EndReason reason) =>
        new(
            (uint)_transport.FramesSent,
            (uint)_link.RingDrops,
            (uint)_link.EncodeFailures,
            (uint)_transport.CongestionSkips,
            reason
        );

    private void Send()
    {
        try
        {
            if (_scheduling is not null)
            {
                Volatile.Write(ref _priority, _scheduling.Raise() == SchedulingResult.Raised ? 1 : 2);
            }

            // The clock's first long wait creates the stop token's wait handle and this thread's wait state: here, so
            // that it is not in the steady state.
            _senderStop.Token.WaitHandle.WaitOne(0);
            using RecordSealer sealer = Connection.SendDirection.NewSealer();
            Stream(sealer);
        }
#pragma warning disable CA1031 // Handed to the receive thread, which closes the session and rethrows it from Run.
        catch (Exception e)
#pragma warning restore CA1031
        {
            Volatile.Write(ref _failure, ExceptionDispatchInfo.Capture(e));
        }
        finally
        {
            lock (_gate)
            {
                _senderDone = true;
            }
        }
    }

    private void Stream(RecordSealer sealer)
    {
        CancellationToken stop = _senderStop.Token;
        SocketAddress peer = Connection.Peer!;
        bool linkEnded = false;
        long allocatedAtSteadyFrom = -1;
        while (true)
        {
            long now = _clock.Now;
            Queued(now);
            Drain(now);
            while (!linkEnded && _transport.HasRoom)
            {
                RingTake take = _link.Take(TimeSpan.Zero, stop, out RingLease lease);
                if (take == RingTake.Stopped)
                {
                    return;
                }

                if (take == RingTake.Timeout)
                {
                    break;
                }

                linkEnded = take == RingTake.End;
                Admit(take, lease, now);
            }

            Requests(now);
            long notBefore;
            while (true)
            {
                now = _clock.Now;
                if (!_transport.TryNextPacket(now, _plaintext, out int length, out notBefore))
                {
                    break;
                }

                Debug.Assert(length <= MediaLimits.MaxPlaintext, "a sealed plaintext is at most 1,168 bytes");
                int sealedLength = sealer.Seal(Connection.Id, _plaintext.AsSpan(0, length), _sealed);
                if (_stream is null)
                {
                    _socket.Send(_sealed.AsSpan(0, sealedLength), peer);
                }
                else
                {
                    if (!Offer(sealedLength, stop))
                    {
                        return;
                    }

                    now = _clock.Now;
                }

                _transport.Sent(HostConnection.PacketNumber(_sealed), sealedLength, now);
                Queued(now);
            }

            Publish(ref allocatedAtSteadyFrom);
            if (notBefore != long.MaxValue)
            {
                if (!_clock.WaitUntil(notBefore, stop))
                {
                    return;
                }

                continue;
            }

            if (linkEnded)
            {
                break;
            }

            RingTake idle = _link.Take(IdleTake, stop, out RingLease next);
            if (idle == RingTake.Stopped)
            {
                return;
            }

            linkEnded = idle == RingTake.End;
            Admit(idle, next, _clock.Now);
        }

        EndReason reason = _link.EndReason ?? EndReason.Stopped;
        Volatile.Write(ref _workerReason, (int)reason);
        lock (_gate)
        {
            _ended = Counts(reason);
            _hasEnded = true;
        }
    }

    // Over TCP a record the send buffer has no room for is neither dropped nor sealed again: the same bytes are
    // offered every millisecond until they fit, before any later record. Each wake reads the buffer's occupancy and
    // what the receive thread posted, so a Feedback still lowers the rate while the buffer is full. False when the
    // connection is closed or the session stops.
    private bool Offer(int sealedLength, CancellationToken stop)
    {
        while (true)
        {
            StreamSend sent = _stream!.Send(_sealed.AsSpan(0, sealedLength), reserved: false);
            if (sent == StreamSend.Queued)
            {
                return true;
            }

            if (sent == StreamSend.Closed)
            {
                Volatile.Write(ref _streamClosed, 1);
                return false;
            }

            if (!_clock.WaitUntil(_clock.Now + _clock.Frequency / 1000, stop))
            {
                return false;
            }

            long now = _clock.Now;
            Queued(now);
            Drain(now);
            Requests(now);
        }
    }

    // The TCP skip rule reads the send buffer's occupancy after each send and each wake of this thread.
    private void Queued(long now)
    {
        if (_stream is not null)
        {
            _transport.SetQueuedBytes(_stream.QueuedBytes, now);
        }
    }

    private void Admit(RingTake take, in RingLease lease, long now)
    {
        if (take == RingTake.Lease)
        {
            try
            {
                _transport.OnLease(
                    lease.FrameNumber,
                    lease.Kind,
                    lease.Reference,
                    lease.RequestNumber,
                    lease.CaptureTicks,
                    lease.EncodedTicks,
                    lease.Bytes,
                    now
                );
            }
            finally
            {
                _link.Release(lease);
            }
        }
        else if (take == RingTake.Outcome && lease.Outcome is { } outcome)
        {
            _transport.OnOutcome(lease.FrameNumber, outcome, lease.CaptureTicks, lease.RequestNumber, now);
        }
        else
        {
            return;
        }

        Requests(now);
    }

    private void Requests(long now)
    {
        while (_transport.TryTakeRequest(now, out EncoderRequest request))
        {
            _link.Request(request);
        }
    }

    // What the receive thread posted, in order: its own sends go to the send history before a Feedback that may name
    // them is applied.
    private void Drain(long now)
    {
        while (true)
        {
            Posted posted;
            lock (_gate)
            {
                if (_postedCount == 0)
                {
                    return;
                }

                posted = _posted[_postedHead];
                _postedBytes.AsSpan(_postedHead * MediaLimits.MaxPlaintext, posted.Length).CopyTo(_taken);
                _postedHead = (_postedHead + 1) % PostedEntries;
                _postedCount--;
            }

            if (posted.Length == 0)
            {
                _transport.Sent(posted.PacketNumber, posted.SealedBytes, posted.At);
            }
            else if (MediaParser.Parse(_taken.AsSpan(0, posted.Length), out MediaMessage message) == MediaRejection.None)
            {
                if (message.Type == MediaType.Feedback)
                {
                    _transport.OnFeedback(message, now);
                }
                else if (message.Type == MediaType.Recover)
                {
                    _transport.OnRecover(message, now);
                }
            }
        }
    }

    private void Publish(ref long allocatedAtSteadyFrom)
    {
        if (_transport.TryTakeRateChange(out RateChange change))
        {
            lock (_gate)
            {
                _rate = change;
                _hasRate = true;
            }
        }

        int sent = (int)_transport.FramesSent;
        if (sent == Volatile.Read(ref _framesSent))
        {
            return;
        }

        Volatile.Write(ref _framesSent, sent);
        if (allocatedAtSteadyFrom < 0 && sent >= SteadyFrom)
        {
            allocatedAtSteadyFrom = GC.GetAllocatedBytesForCurrentThread();
        }
        else if (allocatedAtSteadyFrom >= 0 && sent >= SteadyTo && Volatile.Read(ref _steadyAllocatedBytes) < 0)
        {
            Volatile.Write(ref _steadyAllocatedBytes, GC.GetAllocatedBytesForCurrentThread() - allocatedAtSteadyFrom);
        }
    }

    private readonly record struct Posted(ulong PacketNumber, int SealedBytes, long At, int Length);
}
