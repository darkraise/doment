using System.Globalization;
using System.Net;
using System.Runtime.ExceptionServices;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Protocol.Control;
using Doment.Protocol.Secure;
using Doment.Protocol.Skeleton;
using Doment.Worker;

namespace Doment.Host;

// Without ClearSessions every session runs over a sealed connection: the receive thread answers handshakes, opens each
// sealed datagram and hands its plaintext to the router, the endpoint's only dispatch.
public sealed class HostEndpoint
{
    // How often the receive loop wakes with no datagram, to apply the session's timed rules.
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(20);
    private const int SteadyFrom = 100;
    private const int SteadyTo = 1100;
    private const int MaxConnections = 64;
    private const int HandshakeSeconds = 5;
    private const int IdleSeconds = 3;
    private const byte NotPairedReason = 1;
    private const byte NoCommonSuiteReason = 1;
    private const byte RevokedReason = 1;
    private const int RevokedClosedCount = 3;

    private readonly IDatagramSocket _socket;
    private readonly Func<IMediaLink> _links;
    private readonly IMonotonicClock _clock;
    private readonly TextWriter _log;
    private readonly HostSecurity _security;
    private readonly PolicyDecisionPoint _policy;
    private readonly MessageRouter _router;
    private readonly HandshakeAdmission _admission;
    private readonly HostPairing _pairing;
    private readonly long[] _rejected = new long[(int)Rejection.AcceptMismatch + 1];
    private readonly long[] _secureRejected = new long[(int)SecureRejection.Reason + 1];
    private readonly byte[] _control = new byte[SkeletonLimits.MaxDatagram];
    private readonly byte[] _handshake = new byte[SecureLimits.MaxDatagram];
    private readonly byte[] _opened = new byte[SecureLimits.MaxDatagram];
    private readonly Dictionary<uint, HostConnection> _connections = [];
    private readonly List<PendingHandshake> _pending = [];
    private readonly List<RefusedFinish> _refused = [];
    private readonly List<HostConnection> _closing = [];
    private long _clear;
    private long _unknownConnection;
    private long _handshakesDropped;
    private long _receivedAt;
    private HostSession? _session;
    private HostSession? _lastSession;
    private uint _lastClosedId;
    private SocketAddress? _lastClosedPeer;
    private HostSession? _measured;
    private long _allocatedAtSteadyFrom = -1;
    private long _receiveSteadyAllocatedBytes = -1;

    public HostEndpoint(
        IDatagramSocket socket,
        Func<IMediaLink> links,
        IMonotonicClock clock,
        TextWriter log,
        HostSecurity security
    )
    {
        ArgumentNullException.ThrowIfNull(security);
        _socket = socket;
        _links = links;
        _clock = clock;
        _log = log;
        _security = security;
        _policy = new PolicyDecisionPoint(security.Capabilities, security.Devices.Entries.Select(e => e.Id));
        _router = new MessageRouter(_policy);
        _admission = new HandshakeAdmission(clock);
        _pairing = new HostPairing(socket, clock, log, security, _policy);
        _router.Register(MessageType.Hello, OnHello);
        _router.Register(MessageType.Keepalive, OnKeepalive);
        _router.Register(MessageType.Probe, OnProbe);
        _router.Register(MessageType.Bye, OnBye);
    }

    public HostRequests Requests { get; } = new();

    public long? SenderSteadyAllocatedBytes => Volatile.Read(ref _lastSession)?.SenderSteadyAllocatedBytes;

    public long? ReceiveSteadyAllocatedBytes =>
        Volatile.Read(ref _receiveSteadyAllocatedBytes) is >= 0 and var bytes ? bytes : null;

    // Runs the receive loop on the calling thread; returns once the stop's End is sent and the socket is closed.
    public void Run(CancellationToken stop)
    {
        // Larger than the largest valid datagram, so that a truncated oversized one fails the parser.
        var buffer = new byte[SkeletonLimits.MaxDatagram * 2];
        var from = new SocketAddress(_socket.LocalAddress.Family);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (_socket.TryReceive(buffer, from, Tick, out int length))
                {
                    Handle(buffer.AsSpan(0, length), from, _clock.Now);
                }

                Poll();
                MeasureSteady();
            }

            Stop();
        }
        catch
        {
            CloseAfterFailure();
            throw;
        }
        finally
        {
            _socket.Dispose();
        }
    }

    private void Stop()
    {
        _pairing.Stop();
        if (_session is not null)
        {
            Close("stopped", stopping: true);
        }

        if (_security.ClearSessions)
        {
            return;
        }

        CloseConnections("stopped");
        ForgetHandshakes();
        _log.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"endpoint stop clear {_clear} unknownConnection {_unknownConnection} handshakesDropped {_handshakesDropped}"
            )
        );
        for (int i = 0; i < _secureRejected.Length; i++)
        {
            if (_secureRejected[i] > 0)
            {
                _log.WriteLine(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"rejected {((SecureRejection)i).Identifier()} {_secureRejected[i]}"
                    )
                );
            }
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

    // An exception is leaving Run: close the open session and every connection, keeping that exception as the one Run
    // throws.
#pragma warning disable CA1031 // A second failure while closing would hide the first, which is the cause.
    private void CloseAfterFailure()
    {
        try
        {
            if (_session is not null)
            {
                Close("stopped", stopping: false);
            }
        }
        catch (Exception) { }

        try
        {
            _pairing.Stop();
            CloseConnections("stopped");
            ForgetHandshakes();
        }
        catch (Exception) { }
    }
#pragma warning restore CA1031

    private void Handle(ReadOnlySpan<byte> datagram, SocketAddress from, long receivedAt)
    {
        if (_security.ClearSessions)
        {
            HandleClear(datagram, from, receivedAt);
            return;
        }

        // Counted before any parsing, so short, magic and version never appear as rejected counts.
        if (!IsVersion1(datagram))
        {
            _clear++;
            return;
        }

        SecureRejection rejection = SecureParser.Parse(datagram, out SecureMessage message);
        if (rejection != SecureRejection.None)
        {
            _secureRejected[(int)rejection]++;
            return;
        }

        switch (message.Type)
        {
            case SecureType.ClientHello:
                ClientHello(datagram, message.Token, from);
                break;

            case SecureType.ClientFinish:
                ClientFinish(datagram, message.ConnectionId, from);
                break;

            case SecureType.Sealed:
                Sealed(datagram, message.ConnectionId, from, receivedAt);
                break;

            case SecureType.PairHello:
            case SecureType.PairNonce:
            case SecureType.PairConfirm:
            case SecureType.PairRefused:
                HandlePairing(datagram, message, from);
                break;

            default:
                break;
        }
    }

    private void HandleClear(ReadOnlySpan<byte> datagram, SocketAddress from, long receivedAt)
    {
        // Only pairing leaves the M1 path, so a version-1 datagram of any other type still counts as rejected version.
        if (IsVersion1(datagram) && datagram[3] is >= (byte)SecureType.PairHello and <= (byte)SecureType.PairRefused)
        {
            if (SecureParser.Parse(datagram, out SecureMessage pairing) == SecureRejection.None)
            {
                HandlePairing(datagram, pairing, from);
            }

            return;
        }

        Rejection rejection = SkeletonParser.Parse(datagram, out SkeletonMessage message);
        if (rejection != Rejection.None)
        {
            _rejected[(int)rejection]++;
            return;
        }

        switch (message.Type)
        {
            case MessageType.Hello:
                Hello(message.Session, message.Parameters, from, connection: null);
                break;

            case MessageType.Keepalive when _session is { } active && active.IsFrom(message.Session, from):
                active.LastHeard = _clock.Now;
                break;

            case MessageType.Probe when _session is { } active && active.IsFrom(message.Session, from):
                active.LastHeard = _clock.Now;
                ProbeReply(message, receivedAt, from, connection: null);
                break;

            case MessageType.Bye when _session is { } active && active.IsFrom(message.Session, from):
                Close("bye", stopping: false);
                break;

            default:
                break;
        }
    }

    private void HandlePairing(ReadOnlySpan<byte> datagram, in SecureMessage message, SocketAddress from) =>
        _pairing.Handle(datagram, message, from);

    private void ClientHello(ReadOnlySpan<byte> datagram, ReadOnlySpan<byte> token, SocketAddress from)
    {
        // A signature is randomised, so a new HostHello sealed under the same handshake nonce would reuse it.
        int fromSource = 0;
        foreach (PendingHandshake pending in _pending)
        {
            if (!pending.From.Equals(from))
            {
                continue;
            }

            if (datagram.SequenceEqual(pending.ClientHello))
            {
                _socket.Send(pending.HostHello, from);
                return;
            }

            fromSource++;
        }

        Admission admission = _admission.Admit(_pending.Count, fromSource, from, token);
        if (admission == Admission.Drop)
        {
            _handshakesDropped++;
            return;
        }

        if (admission == Admission.Retry)
        {
            int n = _admission.WriteRetry(from, _handshake);
            _socket.Send(_handshake.AsSpan(0, n), from);
            return;
        }

        uint id = NewConnectionId();
        HandshakeStatus status = HostHandshake.Start(
            _security.Key,
            datagram,
            id,
            _handshake,
            out int length,
            out HostHandshake? handshake
        );
        if (status == HandshakeStatus.Ok)
        {
            byte[] hostHello = _handshake.AsSpan(0, length).ToArray();
            _pending.Add(new PendingHandshake(id, Copy(from), datagram.ToArray(), hostHello, handshake!, _clock.Now));
            _socket.Send(hostHello, from);
        }
        else if (status == HandshakeStatus.NoCommonSuite)
        {
            int n = SecureWriter.WriteHelloRefused(_handshake, NoCommonSuiteReason);
            _socket.Send(_handshake.AsSpan(0, n), from);
        }
    }

    private void ClientFinish(ReadOnlySpan<byte> datagram, uint id, SocketAddress from)
    {
        foreach (RefusedFinish refused in _refused)
        {
            if (refused.From.Equals(from) && datagram.SequenceEqual(refused.ClientFinish))
            {
                _socket.Send(refused.Refusal, from);
                return;
            }
        }

        // A repeat of an accepted ClientFinish finds no handshake: a pending handshake becomes at most one connection.
        int index = PendingIndex(id);
        if (index < 0 || !_pending[index].From.Equals(from))
        {
            return;
        }

        PendingHandshake pending = _pending[index];
        if (_connections.Count >= MaxConnections)
        {
            _handshakesDropped++;
            Forget(index);
            return;
        }

        HandshakeStatus status = pending.Handshake.Finish(datagram, out DeviceId device);
        if (status == HandshakeStatus.Ok && _policy.Authorize(device, Channel.Control) == Decision.Allow)
        {
            var connection = new HostConnection(pending.Handshake.TakeKeys(), pending.From, _socket, _clock.Now);
            Forget(index);
            _connections.Add(id, connection);
            _log.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"connection {id:x8} open peer {connection.PeerText} device {device.Display}"
                )
            );
            return;
        }

        if (status == HandshakeStatus.Ok)
        {
            int n = pending.Handshake.WriteRefused(NotPairedReason, _handshake);
            byte[] refusal = _handshake.AsSpan(0, n).ToArray();
            _refused.Add(new RefusedFinish(pending.From, datagram.ToArray(), refusal, _clock.Now));
            _socket.Send(refusal, from);
            Line(HandshakeLine.Refused, from, device.Display, "not-paired");
        }
        else if (status == HandshakeStatus.BadSignature)
        {
            Line(HandshakeLine.Failed, from, pending.Handshake.Claimed.Display, "bad-signature");
        }
        else
        {
            Line(HandshakeLine.Failed, from, "-", "open-failed");
        }

        Forget(index);
    }

    private void Sealed(ReadOnlySpan<byte> datagram, uint id, SocketAddress from, long receivedAt)
    {
        if (!_connections.TryGetValue(id, out HostConnection? connection))
        {
            _unknownConnection++;
            return;
        }

        if (!from.Equals(connection.Peer))
        {
            connection.WrongPeer++;
            return;
        }

        OpenStatus opened = connection.Open(datagram, _opened, out int length);
        if (opened != OpenStatus.Opened)
        {
            if (opened == OpenStatus.Replayed)
            {
                connection.Replayed++;
            }
            else
            {
                connection.FailedOpen++;
            }

            return;
        }

        connection.Opened++;
        connection.LastHeard = _clock.Now;
        ReadOnlySpan<byte> plaintext = _opened.AsSpan(0, length);
        if (IsVersion1(plaintext))
        {
            // Only the host sends inner version-1 messages.
            SecureRejection inner = SecureParser.Parse(plaintext, out _);
            _secureRejected[(int)(inner == SecureRejection.None ? SecureRejection.Type : inner)]++;
            return;
        }

        Rejection rejection = SkeletonParser.Parse(plaintext, out SkeletonMessage message);
        if (rejection != Rejection.None)
        {
            _rejected[(int)rejection]++;
            return;
        }

        _receivedAt = receivedAt;
        RouteOutcome outcome = _router.Route(message, connection, out Channel channel);
        if (outcome == RouteOutcome.Denied)
        {
            connection.Denied++;
            int n = SecureWriter.WriteDenied(_control, (byte)channel);
            connection.Send(_control.AsSpan(0, n));
        }
        else if (outcome == RouteOutcome.Revoked)
        {
            int n = SecureWriter.WriteClosed(_control, RevokedReason);
            connection.Send(_control.AsSpan(0, n));
            End(connection, "revoked");
        }
    }

    private void OnHello(in SkeletonMessage message, HostConnection connection) =>
        Hello(message.Session, message.Parameters, connection.Peer!, connection);

    private void OnKeepalive(in SkeletonMessage message, HostConnection connection)
    {
        if (SessionOf(connection, message.Session) is { } active)
        {
            active.LastHeard = _clock.Now;
        }
    }

    private void OnProbe(in SkeletonMessage message, HostConnection connection)
    {
        if (SessionOf(connection, message.Session) is { } active)
        {
            active.LastHeard = _clock.Now;
            ProbeReply(message, _receivedAt, active.Peer, connection);
        }
    }

    private void OnBye(in SkeletonMessage message, HostConnection connection)
    {
        if (SessionOf(connection, message.Session) is not null)
        {
            Close("bye", stopping: false);
        }
    }

    private HostSession? SessionOf(HostConnection connection, uint id) =>
        _session is { } active && ReferenceEquals(active.Connection, connection) && active.Id == id ? active : null;

    private void Hello(uint id, StreamParameters parameters, SocketAddress from, HostConnection? connection)
    {
        if (_lastClosedPeer is not null && id == _lastClosedId && from.Equals(_lastClosedPeer))
        {
            return;
        }

        if (_session is { } active)
        {
            if (active.IsFrom(id, from) && ReferenceEquals(active.Connection, connection))
            {
                active.LastHeard = _clock.Now;
                Accept(active.Id, active.Parameters, active.Peer, connection);
            }
            else
            {
                Busy(id, BusyReason.Busy, from, connection);
            }

            return;
        }

        if (!parameters.InBounds)
        {
            Busy(id, BusyReason.OutOfRange, from, connection);
            return;
        }

        IMediaLink link = _links();
        MediaStartStatus status;
        SocketAddress peer = connection?.Peer ?? Copy(from);
        try
        {
            status = link.Start(
                new CaptureFormat(parameters.Width, parameters.Height, parameters.FramesPerSecond),
                parameters.Frames
            );
            if (status == MediaStartStatus.Ok)
            {
                Accept(id, parameters, peer, connection);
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
            Busy(
                id,
                status == MediaStartStatus.Unsupported ? BusyReason.OutOfRange : BusyReason.CaptureUnavailable,
                from,
                connection
            );
            return;
        }

        HostSession session = HostSession.Open(id, peer, parameters, link, _socket, _clock, connection);
        _session = session;
        Volatile.Write(ref _lastSession, session);
        _log.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"session {id:x8} open peer {session.PeerText} {parameters.Width}x{parameters.Height} fps {parameters.FramesPerSecond} frames {parameters.Frames}"
            )
        );
    }

    private void Poll()
    {
        while (Requests.TryTake(out HostRequest? request))
        {
            Serve(request!);
        }

        PollSession();
        if (!_security.ClearSessions)
        {
            PollConnections();
        }

        _pairing.Poll();
    }

    private void Serve(HostRequest request)
    {
        switch (request)
        {
            case OpenPairingRequest open:
                _pairing.Open(open.Duration, open.Observer);
                break;

            case AnswerPairingRequest answer:
                _pairing.Answer(answer.Observer, answer.Accept);
                break;

            case ClosePairingRequest close:
                _pairing.Close(close.Observer);
                break;

            case ListDevicesRequest list:
                PairedEntry[] entries = [.. _security.Devices.Entries];
                Callback.Run(_log, () => list.Reply(entries));
                break;

            case RevokeRequest revoke:
                RevokeReply reply = Revoke(revoke.TypedId);
                Callback.Run(_log, () => revoke.Reply(reply));
                break;

            default:
                break;
        }
    }

    // The device leaves the policy decision point and loses its connections even when the list cannot be written.
    private RevokeReply Revoke(string typedId)
    {
        IReadOnlyList<PairedEntry> entries = _security.Devices.Entries;
        IdMatch match = DeviceId.Match(typedId, [.. entries.Select(e => e.Id)], out int index);
        if (match == IdMatch.Many)
        {
            return new RevokeReply(RevokeOutcome.Ambiguous, 0, null, null, null);
        }

        if (match != IdMatch.One)
        {
            return new RevokeReply(RevokeOutcome.NoDevice, 0, null, null, null);
        }

        PairedEntry entry = entries[index];
        KeyStoreResult removed = _security.Devices.Remove(entry.Id);
        _policy.Remove(entry.Id);
        int sessions = 0;
        foreach (HostConnection connection in _connections.Values.Where(c => c.Device == entry.Id).ToList())
        {
            int n = SecureWriter.WriteClosed(_control, RevokedReason);
            for (int i = 0; i < RevokedClosedCount; i++)
            {
                connection.Send(_control.AsSpan(0, n));
            }

            if (ReferenceEquals(_session?.Connection, connection))
            {
                sessions++;
            }

            End(connection, "revoked");
        }

        _log.WriteLine(
            string.Create(CultureInfo.InvariantCulture, $"revoked {entry.Id.Display} sessions {sessions} {entry.Name}")
        );
        return removed.Status == KeyStoreStatus.Ok
            ? new RevokeReply(RevokeOutcome.Revoked, sessions, entry, null, null)
            : new RevokeReply(RevokeOutcome.ListNotWritten, sessions, entry, removed.Path, removed.Detail);
    }

    private void PollSession()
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

        active.ReportWorker(_log);
        if (active.NoBye)
        {
            Close("no-bye", stopping: false);
        }
        else if (!active.WorkerEnded && _clock.Now - active.LastHeard >= 3 * _clock.Frequency)
        {
            Close("client-lost", stopping: false);
        }
    }

    // A connection with a session closes only with its session, under the session's rules.
    private void PollConnections()
    {
        long now = _clock.Now;
        foreach (HostConnection connection in _connections.Values)
        {
            if (
                !ReferenceEquals(_session?.Connection, connection)
                && now - connection.LastHeard >= IdleSeconds * _clock.Frequency
            )
            {
                _closing.Add(connection);
            }
        }

        foreach (HostConnection connection in _closing)
        {
            CloseConnection(connection, "client-lost");
        }

        _closing.Clear();
        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            if (now - _pending[i].StartedAt >= HandshakeSeconds * _clock.Frequency)
            {
                Line(HandshakeLine.Expired, _pending[i].From, "-", "timeout");
                Forget(i);
            }
        }

        for (int i = _refused.Count - 1; i >= 0; i--)
        {
            if (now - _refused[i].RefusedAt >= HandshakeSeconds * _clock.Frequency)
            {
                _refused.RemoveAt(i);
            }
        }

        if (_admission.TakeDroppedLine(_handshakesDropped))
        {
            _log.WriteLine(string.Create(CultureInfo.InvariantCulture, $"handshakes dropped {_handshakesDropped}"));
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
        string ended = failure is null ? end : "stopped";
        try
        {
            active.Close(ended, stopping, _rejected, _log, _control);
        }
        catch when (active.Failure is not null) { }
        finally
        {
            active.Dispose();
            if (active.Connection is { } connection)
            {
                CloseConnection(connection, ended);
            }
        }

        (failure ?? active.Failure)?.Throw();
    }

    private void End(HostConnection connection, string end)
    {
        if (ReferenceEquals(_session?.Connection, connection))
        {
            Close(end, stopping: false);
        }
        else
        {
            CloseConnection(connection, end);
        }
    }

    private void CloseConnection(HostConnection connection, string end)
    {
        _connections.Remove(connection.Id);
        _log.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"connection {connection.Id:x8} close peer {connection.PeerText} device {connection.Device.Display} opened {connection.Opened} failedOpen {connection.FailedOpen} replayed {connection.Replayed} wrongPeer {connection.WrongPeer} denied {connection.Denied} end {end}"
            )
        );
        connection.Dispose();
    }

    private void CloseConnections(string end)
    {
        _closing.AddRange(_connections.Values);
        foreach (HostConnection connection in _closing)
        {
            CloseConnection(connection, end);
        }

        _closing.Clear();
    }

    private void ForgetHandshakes()
    {
        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            Forget(i);
        }

        _refused.Clear();
    }

    private void Forget(int index)
    {
        _pending[index].Handshake.Dispose();
        _pending.RemoveAt(index);
    }

    private int PendingIndex(uint id)
    {
        for (int i = 0; i < _pending.Count; i++)
        {
            if (_pending[i].Id == id)
            {
                return i;
            }
        }

        return -1;
    }

    private uint NewConnectionId()
    {
        while (true)
        {
            uint id = HostHandshake.NewConnectionId();
            if (!_connections.ContainsKey(id) && PendingIndex(id) < 0)
            {
                return id;
            }
        }
    }

    private void Line(HandshakeLine kind, SocketAddress from, string device, string reason)
    {
        if (!_admission.TakeLine(kind, out long heldBack))
        {
            return;
        }

        string held = heldBack > 0 ? string.Create(CultureInfo.InvariantCulture, $" ({heldBack} held back)") : "";
        _log.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"handshake {KindText(kind)} peer {HostSession.Format(from)} device {device} reason {reason}{held}"
            )
        );
    }

    private static string KindText(HandshakeLine kind) =>
        kind switch
        {
            HandshakeLine.Refused => "refused",
            HandshakeLine.Failed => "failed",
            _ => "expired",
        };

    private void Send(ReadOnlySpan<byte> plaintext, SocketAddress to, HostConnection? connection)
    {
        if (connection is null)
        {
            _socket.Send(plaintext, to);
        }
        else
        {
            connection.Send(plaintext);
        }
    }

    private void Accept(uint id, StreamParameters parameters, SocketAddress to, HostConnection? connection)
    {
        int n = SkeletonWriter.WriteAccept(_control, id, parameters);
        Send(_control.AsSpan(0, n), to, connection);
    }

    private void ProbeReply(in SkeletonMessage probe, long receivedAt, SocketAddress to, HostConnection? connection)
    {
        ulong t2 = (ulong)Nanoseconds.FromTicks(receivedAt, _clock.Frequency);
        ulong t3 = (ulong)Nanoseconds.FromTicks(_clock.Now, _clock.Frequency);
        int n = SkeletonWriter.WriteProbeReply(_control, probe.Session, probe.ProbeSequence, probe.T1, t2, t3);
        Send(_control.AsSpan(0, n), to, connection);
    }

    private void Busy(uint id, BusyReason reason, SocketAddress to, HostConnection? connection)
    {
        int n = SkeletonWriter.WriteBusy(_control, id, reason);
        Send(_control.AsSpan(0, n), to, connection);
        _log.WriteLine(string.Create(CultureInfo.InvariantCulture, $"busy {(int)reason} peer {HostSession.Format(to)}"));
    }

    private static bool IsVersion1(ReadOnlySpan<byte> datagram) =>
        datagram.Length >= SecureLimits.HeaderBytes && datagram[0] == 0x44 && datagram[1] == 0x4D && datagram[2] == 1;

    internal static SocketAddress Copy(SocketAddress address)
    {
        var copy = new SocketAddress(address.Family, address.Size);
        address.Buffer.CopyTo(copy.Buffer);
        return copy;
    }

    private sealed record PendingHandshake(
        uint Id,
        SocketAddress From,
        byte[] ClientHello,
        byte[] HostHello,
        HostHandshake Handshake,
        long StartedAt
    );

    private sealed record RefusedFinish(SocketAddress From, byte[] ClientFinish, byte[] Refusal, long RefusedAt);
}
