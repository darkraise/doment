using System.Globalization;
using System.Net;
using System.Runtime.ExceptionServices;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Protocol.Secure;
using Doment.Protocol.Skeleton;
using Doment.Worker;

namespace Doment.Host;

// One streaming session. The endpoint's receive thread calls every public member; the sender thread only streams
// fragments, then repeats End and raises NoBye. A session of a sealed connection seals every datagram: the sender
// thread with its own sealer, the receive thread through the connection.
internal sealed class HostSession : IDisposable
{
    private const int EndRepeats = 10;
    private const int SteadyFrom = 100;
    private const int SteadyTo = 1100;
    private static readonly TimeSpan TakeTimeout = TimeSpan.FromMilliseconds(100);

    private readonly IMediaLink _link;
    private readonly IDatagramSocket _socket;
    private readonly IMonotonicClock _clock;
    private readonly CancellationTokenSource _senderStop = new();
    private readonly byte[] _senderBuffer = new byte[SkeletonLimits.MaxDatagram];
    private readonly byte[] _sealedBuffer = new byte[SecureLimits.MaxDatagram];
    private readonly Thread _sender;
    private int _framesSent;
    private int _workerReason;
    private bool _noBye;
    private bool _workerReported;
    private long _steadyAllocatedBytes = -1;
    private ExceptionDispatchInfo? _failure;

    private HostSession(
        uint id,
        SocketAddress peer,
        StreamParameters parameters,
        IMediaLink link,
        IDatagramSocket socket,
        IMonotonicClock clock,
        HostConnection? connection
    )
    {
        Id = id;
        Connection = connection;
        Peer = peer;
        PeerText = Format(peer);
        Parameters = parameters;
        _link = link;
        _socket = socket;
        _clock = clock;
        LastHeard = clock.Now;
        _sender = new Thread(Send) { IsBackground = true, Name = "doment-host-sender" };
    }

    public uint Id { get; }

    public HostConnection? Connection { get; }

    public SocketAddress Peer { get; }

    public string PeerText { get; }

    public StreamParameters Parameters { get; }

    public long LastHeard { get; set; }

    public bool WorkerEnded => Volatile.Read(ref _workerReason) != 0;

    public bool NoBye => Volatile.Read(ref _noBye);

    // What ended the sender thread abnormally (a send that failed for a reason other than loss), for the receive
    // thread to close the session and rethrow.
    public ExceptionDispatchInfo? Failure => Volatile.Read(ref _failure);

    // Published by the sender thread after each frame's last fragment.
    public int FramesSent => Volatile.Read(ref _framesSent);

    public long? SenderSteadyAllocatedBytes => Volatile.Read(ref _steadyAllocatedBytes) is >= 0 and var bytes ? bytes : null;

    // The link has started; the caller has sent the Accept, so the client sees it before any fragment.
    public static HostSession Open(
        uint id,
        SocketAddress peer,
        StreamParameters parameters,
        IMediaLink link,
        IDatagramSocket socket,
        IMonotonicClock clock,
        HostConnection? connection
    )
    {
        var session = new HostSession(id, peer, parameters, link, socket, clock, connection);
        session._sender.Start();
        return session;
    }

    public static string Format(SocketAddress address)
    {
        var any = new IPEndPoint(
            address.Family == System.Net.Sockets.AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any,
            0
        );
        return any.Create(address).ToString() ?? string.Empty;
    }

    public bool IsFrom(uint id, SocketAddress from) => id == Id && from.Equals(Peer);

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
            log.WriteLine("worker " + ((EndReason)reason).Identifier());
        }
    }

    // stopping: the endpoint is shutting down, so one End with reason Stopped goes out and no Bye is awaited.
    public void Close(string end, bool stopping, Span<long> rejected, TextWriter log, Span<byte> buffer)
    {
        _senderStop.Cancel();
        _sender.Join();
        _link.Stop();
        while (_link.Take(TimeSpan.Zero, CancellationToken.None, out RingLease lease) == RingTake.Lease)
        {
            _link.Release(lease);
        }

        EndReason worker = _link.EndReason ?? EndReason.Stopped;
        if (Volatile.Read(ref _workerReason) == 0)
        {
            Volatile.Write(ref _workerReason, (int)worker);
        }

        int framesSent = Volatile.Read(ref _framesSent);
        if (stopping)
        {
            int n = SkeletonWriter.WriteEnd(
                buffer,
                Id,
                (uint)framesSent,
                (uint)_link.RingDrops,
                (uint)_link.EncodeFailures,
                EndReason.Stopped
            );
            if (Connection is { } connection)
            {
                connection.Send(buffer[..n]);
            }
            else
            {
                _socket.Send(buffer[..n], Peer);
            }
        }

        ReportWorker(log);
        long total = 0;
        foreach (long count in rejected)
        {
            total += count;
        }

        log.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"session {Id:x8} close peer {PeerText} frames {framesSent} ringDrops {_link.RingDrops} encodeFailed {_link.EncodeFailures} recreated {_link.Recreations} rejected {total} end {end} worker {worker.Identifier()}"
            )
        );
        for (int i = 0; i < rejected.Length; i++)
        {
            if (rejected[i] > 0)
            {
                log.WriteLine(
                    string.Create(CultureInfo.InvariantCulture, $"rejected {((Rejection)i).Identifier()} {rejected[i]}")
                );
            }
        }

        rejected.Clear();
    }

    public void Dispose()
    {
        _link.Dispose();
        _senderStop.Dispose();
    }

    private void Send()
    {
        try
        {
            using RecordSealer? sealer = Connection?.SendDirection.NewSealer();
            Stream(sealer);
        }
#pragma warning disable CA1031 // Handed to the receive thread, which closes the session and rethrows it from Run.
        catch (Exception e)
#pragma warning restore CA1031
        {
            Volatile.Write(ref _failure, ExceptionDispatchInfo.Capture(e));
        }
    }

    private void Stream(RecordSealer? sealer)
    {
        CancellationToken stop = _senderStop.Token;
        int sent = 0;
        long allocatedAtSteadyFrom = 0;
        while (true)
        {
            RingTake take = _link.Take(TakeTimeout, stop, out RingLease lease);
            if (take == RingTake.Timeout)
            {
                continue;
            }

            if (take != RingTake.Lease)
            {
                if (take == RingTake.End)
                {
                    break;
                }

                return;
            }

            ReadOnlySpan<byte> frame = lease.Bytes;
            int count = Fragmenter.Count(frame.Length);
            for (int i = 0; i < count; i++)
            {
                int n = Fragmenter.Write(_senderBuffer, Id, lease.FrameNumber, frame, i);
                Transmit(sealer, n);
            }

            long sentAt = _clock.Now;
            int timing = SkeletonWriter.WriteTiming(
                _senderBuffer,
                Id,
                lease.FrameNumber,
                (ulong)Nanoseconds.FromTicks(lease.CaptureTicks, _clock.Frequency),
                (ulong)Nanoseconds.FromTicks(lease.EncodedTicks, _clock.Frequency),
                (ulong)Nanoseconds.FromTicks(sentAt, _clock.Frequency)
            );
            Transmit(sealer, timing);
            _link.Release(lease);
            sent++;
            Volatile.Write(ref _framesSent, sent);
            if (sent == SteadyFrom)
            {
                allocatedAtSteadyFrom = GC.GetAllocatedBytesForCurrentThread();
            }
            else if (sent == SteadyTo)
            {
                Volatile.Write(ref _steadyAllocatedBytes, GC.GetAllocatedBytesForCurrentThread() - allocatedAtSteadyFrom);
            }
        }

        EndReason reason = _link.EndReason ?? EndReason.Stopped;
        Volatile.Write(ref _workerReason, (int)reason);
        long interval = _clock.Frequency / 5;
        long next = _clock.Now;
        for (int i = 0; i < EndRepeats; i++)
        {
            if (!_clock.WaitUntil(next, stop))
            {
                return;
            }

            int n = SkeletonWriter.WriteEnd(
                _senderBuffer,
                Id,
                (uint)sent,
                (uint)_link.RingDrops,
                (uint)_link.EncodeFailures,
                reason
            );
            // Sealed again each time, with a new packet number, which the client's replay window accepts.
            Transmit(sealer, n);
            next += interval;
        }

        if (_clock.WaitUntil(next, stop))
        {
            Volatile.Write(ref _noBye, true);
        }
    }

    private void Transmit(RecordSealer? sealer, int length)
    {
        if (sealer is null)
        {
            _socket.Send(_senderBuffer.AsSpan(0, length), Peer);
            return;
        }

        int sealedLength = sealer.Seal(Connection!.Id, _senderBuffer.AsSpan(0, length), _sealedBuffer);
        _socket.Send(_sealedBuffer.AsSpan(0, sealedLength), Peer);
    }
}
