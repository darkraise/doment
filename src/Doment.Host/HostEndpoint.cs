using System.Globalization;
using System.Net;
using System.Runtime.ExceptionServices;
using Doment.Core.Seams;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Protocol.Skeleton;
using Doment.Worker;

namespace Doment.Host;

public sealed class HostEndpoint(IDatagramSocket socket, Func<IMediaLink> links, IMonotonicClock clock, TextWriter log)
{
    // How often the receive loop wakes with no datagram, to apply the session's timed rules.
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(20);
    private const int SteadyFrom = 100;
    private const int SteadyTo = 1100;

    private readonly long[] _rejected = new long[(int)Rejection.AcceptMismatch + 1];
    private readonly byte[] _control = new byte[SkeletonLimits.MaxDatagram];
    private HostSession? _session;
    private HostSession? _lastSession;
    private uint _lastClosedId;
    private SocketAddress? _lastClosedPeer;
    private HostSession? _measured;
    private long _allocatedAtSteadyFrom = -1;
    private long _receiveSteadyAllocatedBytes = -1;

    public long? SenderSteadyAllocatedBytes => Volatile.Read(ref _lastSession)?.SenderSteadyAllocatedBytes;

    public long? ReceiveSteadyAllocatedBytes =>
        Volatile.Read(ref _receiveSteadyAllocatedBytes) is >= 0 and var bytes ? bytes : null;

    // Runs the receive loop on the calling thread; returns once the stop's End is sent and the socket is closed.
    public void Run(CancellationToken stop)
    {
        // Larger than the largest valid datagram, so that a truncated oversized one fails the parser.
        var buffer = new byte[SkeletonLimits.MaxDatagram * 2];
        var from = new SocketAddress(socket.LocalAddress.Family);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (socket.TryReceive(buffer, from, Tick, out int length))
                {
                    Handle(buffer.AsSpan(0, length), from, clock.Now);
                }

                Poll();
                MeasureSteady();
            }

            if (_session is not null)
            {
                Close("stopped", stopping: true);
            }
        }
        catch
        {
            CloseAfterFailure();
            throw;
        }
        finally
        {
            socket.Dispose();
        }
    }

    // This thread handles a Probe every 200 ms, too few datagrams to count its own, so it reads its counter at its
    // first iteration after the session's 100th and 1,100th frame sent.
    private void MeasureSteady()
    {
        if (_session is not { } active || Volatile.Read(ref _receiveSteadyAllocatedBytes) >= 0)
        {
            return;
        }

        if (!ReferenceEquals(active, _measured))
        {
            _measured = active;
            _allocatedAtSteadyFrom = -1;
        }

        int sent = active.FramesSent;
        if (_allocatedAtSteadyFrom < 0 && sent >= SteadyFrom)
        {
            _allocatedAtSteadyFrom = GC.GetAllocatedBytesForCurrentThread();
        }
        else if (_allocatedAtSteadyFrom >= 0 && sent >= SteadyTo)
        {
            Volatile.Write(ref _receiveSteadyAllocatedBytes, GC.GetAllocatedBytesForCurrentThread() - _allocatedAtSteadyFrom);
        }
    }

    // An exception is leaving Run: close the open session, keeping that exception as the one Run throws.
    private void CloseAfterFailure()
    {
        if (_session is null)
        {
            return;
        }

        try
        {
            Close("stopped", stopping: false);
        }
#pragma warning disable CA1031 // A second failure while closing would hide the first, which is the cause.
        catch (Exception) { }
#pragma warning restore CA1031
    }

    private void Handle(ReadOnlySpan<byte> datagram, SocketAddress from, long receivedAt)
    {
        Rejection rejection = SkeletonParser.Parse(datagram, out SkeletonMessage message);
        if (rejection != Rejection.None)
        {
            _rejected[(int)rejection]++;
            return;
        }

        switch (message.Type)
        {
            case MessageType.Hello:
                Hello(message.Session, message.Parameters, from);
                break;

            case MessageType.Keepalive when _session is { } active && active.IsFrom(message.Session, from):
                active.LastHeard = clock.Now;
                break;

            case MessageType.Probe when _session is { } active && active.IsFrom(message.Session, from):
                active.LastHeard = clock.Now;
                ProbeReply(message, receivedAt, from);
                break;

            case MessageType.Bye when _session is { } active && active.IsFrom(message.Session, from):
                Close("bye", stopping: false);
                break;

            default:
                break;
        }
    }

    private void Hello(uint id, StreamParameters parameters, SocketAddress from)
    {
        if (_lastClosedPeer is not null && id == _lastClosedId && from.Equals(_lastClosedPeer))
        {
            return;
        }

        if (_session is { } active)
        {
            if (active.IsFrom(id, from))
            {
                active.LastHeard = clock.Now;
                Accept(active.Id, active.Parameters, active.Peer);
            }
            else
            {
                Busy(id, BusyReason.Busy, from);
            }

            return;
        }

        if (!parameters.InBounds)
        {
            Busy(id, BusyReason.OutOfRange, from);
            return;
        }

        IMediaLink link = links();
        MediaStartStatus status;
        SocketAddress peer = Copy(from);
        try
        {
            status = link.Start(
                new CaptureFormat(parameters.Width, parameters.Height, parameters.FramesPerSecond),
                parameters.Frames
            );
            if (status == MediaStartStatus.Ok)
            {
                Accept(id, parameters, peer);
            }
        }
        catch
        {
            link.Dispose();
            throw;
        }

        if (status != MediaStartStatus.Ok)
        {
            link.Dispose();
            Busy(id, status == MediaStartStatus.Unsupported ? BusyReason.OutOfRange : BusyReason.CaptureUnavailable, from);
            return;
        }

        HostSession session = HostSession.Open(id, peer, parameters, link, socket, clock);
        _session = session;
        Volatile.Write(ref _lastSession, session);
        log.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"session {id:x8} open peer {session.PeerText} {parameters.Width}x{parameters.Height} fps {parameters.FramesPerSecond} frames {parameters.Frames}"
            )
        );
    }

    private void Poll()
    {
        if (_session is not { } active)
        {
            return;
        }

        if (active.Failure is not null)
        {
            // Close rethrows the sender's failure.
            Close("stopped", stopping: false);
        }

        active.ReportWorker(log);
        if (active.NoBye)
        {
            Close("no-bye", stopping: false);
        }
        else if (!active.WorkerEnded && clock.Now - active.LastHeard >= 3 * clock.Frequency)
        {
            Close("client-lost", stopping: false);
        }
    }

    // Throws the sender's failure once the session is closed; a failed sender closes the session as stopped, also
    // when a Bye arrives before Poll has seen the failure. The sender's failure is the cause, so it wins over one the
    // close itself raises.
    private void Close(string end, bool stopping)
    {
        HostSession active = _session!;
        _session = null;
        _lastClosedId = active.Id;
        _lastClosedPeer = active.Peer;
        ExceptionDispatchInfo? failure = active.Failure;
        try
        {
            active.Close(failure is null ? end : "stopped", stopping, _rejected, log, _control);
        }
        catch when (active.Failure is not null) { }
        finally
        {
            active.Dispose();
        }

        (failure ?? active.Failure)?.Throw();
    }

    private void Accept(uint id, StreamParameters parameters, SocketAddress to)
    {
        int n = SkeletonWriter.WriteAccept(_control, id, parameters);
        socket.Send(_control.AsSpan(0, n), to);
    }

    private void ProbeReply(in SkeletonMessage probe, long receivedAt, SocketAddress to)
    {
        ulong t2 = (ulong)Nanoseconds.FromTicks(receivedAt, clock.Frequency);
        ulong t3 = (ulong)Nanoseconds.FromTicks(clock.Now, clock.Frequency);
        int n = SkeletonWriter.WriteProbeReply(_control, probe.Session, probe.ProbeSequence, probe.T1, t2, t3);
        socket.Send(_control.AsSpan(0, n), to);
    }

    private void Busy(uint id, BusyReason reason, SocketAddress to)
    {
        int n = SkeletonWriter.WriteBusy(_control, id, reason);
        socket.Send(_control.AsSpan(0, n), to);
        log.WriteLine(string.Create(CultureInfo.InvariantCulture, $"busy {(int)reason} peer {HostSession.Format(to)}"));
    }

    private static SocketAddress Copy(SocketAddress address)
    {
        var copy = new SocketAddress(address.Family, address.Size);
        address.Buffer.CopyTo(copy.Buffer);
        return copy;
    }
}
