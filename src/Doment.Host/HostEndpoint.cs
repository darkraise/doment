using System.Globalization;
using System.Net;
using System.Runtime.ExceptionServices;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Core.Transport.Congestion;
using Doment.Protocol.Control;
using Doment.Protocol.Media;
using Doment.Protocol.Secure;
using Doment.Protocol.Skeleton;
using Doment.Worker;

namespace Doment.Host;

// Every session runs over a sealed connection: the receive thread answers handshakes, opens each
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
    private const int NoByeSeconds = 2;
    private const int RecordHeaderBytes = 3;

    private readonly IDatagramSocket _socket;
    private readonly Func<IMediaLink> _links;
    private readonly IMonotonicClock _clock;
    private readonly TextWriter _log;
    private readonly HostSecurity _security;
    private readonly PolicyDecisionPoint _policy;
    private readonly MessageRouter _router;
    private readonly HandshakeAdmission _admission;
    private readonly HostPairing _pairing;
    private readonly IMediaThreadScheduling? _scheduling;
    private readonly long[] _rejected = new long[(int)Rejection.AcceptMismatch + 1];
    private readonly long[] _secureRejected = new long[(int)SecureRejection.Reason + 1];
    private readonly byte[] _control = new byte[SkeletonLimits.MaxDatagram];
    private readonly byte[] _handshake = new byte[SecureLimits.MaxDatagram];
    private readonly byte[] _opened = new byte[SecureLimits.MaxDatagram];
    private readonly long[] _mediaRejected = new long[(int)MediaRejection.TimingOutcome + 1];
    private readonly byte[] _mediaOut = new byte[MediaLimits.MaxPlaintext];
    private readonly byte[] _record = new byte[MediaLimits.MaxPlaintext];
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
    private MediaSession? _media;
    private MediaSession? _lastMedia;
    private StreamEnded? _mediaEnded;
    private bool _priorityPrinted;
    private long _controlDue = long.MaxValue;
    private object? _measured;
    private long _allocatedAtSteadyFrom = -1;
    private long _receiveSteadyAllocatedBytes = -1;

    public HostEndpoint(
        IDatagramSocket socket,
        Func<IMediaLink> links,
        IMonotonicClock clock,
        TextWriter log,
        HostSecurity security,
        IMediaThreadScheduling? scheduling = null
    )
    {
        ArgumentNullException.ThrowIfNull(security);
        _scheduling = scheduling;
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

    public long? SenderSteadyAllocatedBytes =>
        Volatile.Read(ref _lastMedia)?.SenderSteadyAllocatedBytes ?? Volatile.Read(ref _lastSession)?.SenderSteadyAllocatedBytes;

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
                if (_socket.TryReceive(buffer, from, NextWait(), out int length))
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

    // The receive loop wakes for the session's timed rules and, sooner, for a control stream's ack or resend.
    private TimeSpan NextWait()
    {
        if (_controlDue == long.MaxValue)
        {
            return Tick;
        }

        long milliseconds = (_controlDue - _clock.Now) * 1000 / _clock.Frequency;
        return TimeSpan.FromMilliseconds(Math.Clamp(milliseconds + 1, 1, (long)Tick.TotalMilliseconds));
    }

    private void Stop()
    {
        _pairing.Stop();
        if (_session is not null)
        {
            Close("stopped", stopping: true);
        }

        if (_media is not null)
        {
            CloseMedia("stopped", stopping: true);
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

        // What was rejected on the media path since the last session closed.
        for (int i = 0; i < _mediaRejected.Length; i++)
        {
            if (_mediaRejected[i] > 0)
            {
                _log.WriteLine(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"rejected {((MediaRejection)i).Identifier()} {_mediaRejected[i]}"
                    )
                );
            }
        }
    }

    // This thread handles a Probe every 200 ms, too few datagrams to count its own, so it reads its counter at its
    // first iteration after the session's 100th and 1,100th frame sent.
    private void MeasureSteady()
    {
        object? active = (object?)_session ?? _media;
        if (active is null || Volatile.Read(ref _receiveSteadyAllocatedBytes) >= 0)
        {
            return;
        }

        if (!ReferenceEquals(active, _measured))
        {
            _measured = active;
            _allocatedAtSteadyFrom = -1;
        }

        int sent = _session?.FramesSent ?? _media!.FramesSent;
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
            if (_media is not null)
            {
                CloseMedia("stopped", stopping: false);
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
        else if (status == HandshakeStatus.SignFailed)
        {
            // Not a spec reason value: a host key that cannot sign would otherwise look like an unreachable host.
            Line(HandshakeLine.Failed, from, "-", "sign-failed");
        }
        else
        {
            Line(HandshakeLine.Failed, from, "-", "open-failed");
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
            if (plaintext[3] is >= (byte)MediaType.Control and <= (byte)MediaType.Keepalive)
            {
                Media(plaintext, connection, receivedAt);
                return;
            }

            // Only the host sends the other inner version-1 messages.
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

    // A media-format plaintext: the type is authorised before anything it carries is used, and each control record
    // before it is acted on.
    private void Media(ReadOnlySpan<byte> plaintext, HostConnection connection, long receivedAt)
    {
        MediaRejection rejection = MediaParser.Parse(plaintext, out MediaMessage message);
        if (rejection != MediaRejection.None)
        {
            _mediaRejected[(int)rejection]++;
            return;
        }

        RouteOutcome outcome = _router.Route(message.Type, connection, out Channel channel);
        if (outcome != RouteOutcome.Handled)
        {
            Refuse(outcome, channel, connection, MediaRejection.Type);
            return;
        }

        switch (message.Type)
        {
            case MediaType.Probe:
                long t2 = Nanoseconds.FromTicks(receivedAt, _clock.Frequency);
                long t3 = Nanoseconds.FromTicks(_clock.Now, _clock.Frequency);
                int n = MediaWriter.WriteProbeReply(_mediaOut, message.Sequence, message.T1, t2, t3);
                connection.Send(_mediaOut.AsSpan(0, n));
                break;

            case MediaType.Control:
                Control(message, connection);
                break;

            case MediaType.Feedback:
            case MediaType.Recover:
                connection.Media?.Post(plaintext);
                break;

            // A Keepalive carries nothing: opening it was the liveness.
            default:
                break;
        }
    }

    // What a datagram or record that was not authorised gets; true when the connection is gone. Ignored is something
    // only the host sends: it is dropped and counted under the given identifier.
    private bool Refuse(RouteOutcome outcome, Channel channel, HostConnection connection, MediaRejection ignored)
    {
        if (outcome == RouteOutcome.Revoked)
        {
            int n = SecureWriter.WriteClosed(_control, RevokedReason);
            connection.Send(_control.AsSpan(0, n));
            End(connection, "revoked");
            return true;
        }

        if (outcome == RouteOutcome.Denied)
        {
            connection.Denied++;
            int n = SecureWriter.WriteDenied(_control, (byte)channel);
            connection.Send(_control.AsSpan(0, n));
        }
        else
        {
            _mediaRejected[(int)ignored]++;
        }

        return false;
    }

    private void Control(in MediaMessage message, HostConnection connection)
    {
        ControlStream stream = connection.OpenControl(_clock.Frequency);
        if (stream.OnControl(message, _clock.Now) != ControlStatus.Ok)
        {
            // The parser has read the records, so only a datagram larger than a media plaintext gets here.
            _mediaRejected[(int)MediaRejection.Length]++;
            return;
        }

        while (stream.TryTakeRecord(_record, out RecordKind kind, out int length))
        {
            RouteOutcome outcome = _router.AuthorizeRecord(kind, connection, out Channel channel);
            if (outcome != RouteOutcome.Handled)
            {
                if (Refuse(outcome, channel, connection, MediaRejection.ControlRecordKind))
                {
                    return;
                }

                continue;
            }

            if (kind == RecordKind.Bye)
            {
                // The stream ends with the connection, so the ack it would send within 20 ms goes now: at a time past
                // its ack timer TryWrite gives a datagram, and every Control datagram carries the ack.
                if (stream.TryWrite(_clock.Now + _clock.Frequency, _mediaOut, out int n))
                {
                    connection.Send(_mediaOut.AsSpan(0, n));
                }

                End(connection, "bye");
                return;
            }

            var reader = new RecordReader(_record.AsSpan(0, length));
            MediaRejection rejection = reader.Next(out ControlRecord record, out _);
            if (rejection != MediaRejection.None)
            {
                _mediaRejected[(int)rejection]++;
            }
            else if (kind == RecordKind.StreamRequest)
            {
                StreamRequest(record.Parameters, connection, stream);
            }
        }
    }

    private void StreamRequest(StreamParameters parameters, HostConnection connection, ControlStream stream)
    {
        if (_session is not null || _media is not null)
        {
            StreamBusy(BusyReason.Busy, connection, stream);
            return;
        }

        if (!parameters.InBounds)
        {
            StreamBusy(BusyReason.OutOfRange, connection, stream);
            return;
        }

        var session = new MediaSession(connection, parameters, _links(), _socket, _clock, _scheduling);
        MediaStartStatus status;
        try
        {
            status = session.StartLink();
        }
        catch
        {
            session.Dispose();
            throw;
        }

        if (status != MediaStartStatus.Ok)
        {
            session.Dispose();
            StreamBusy(
                status == MediaStartStatus.Unsupported ? BusyReason.OutOfRange : BusyReason.CaptureUnavailable,
                connection,
                stream
            );
            return;
        }

        int n = MediaWriter.WriteRecord(_mediaOut, RecordKind.StreamAccept, parameters);
        if (!stream.Enqueue(RecordKind.StreamAccept, _mediaOut.AsSpan(RecordHeaderBytes, n - RecordHeaderBytes)))
        {
            // 64 of the host's control datagrams are unacknowledged: the stream cannot carry the grant, and its
            // timeout closes the connection.
            session.Dispose();
            return;
        }

        // The session exists before the grant is sealed, so its send history holds the grant, and the grant leaves
        // before the first Media packet.
        connection.Media = session;
        Flush(connection, stream);
        session.Start();
        _media = session;
        Volatile.Write(ref _lastMedia, session);
        _log.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"session {connection.Id:x8} open peer {connection.PeerText} {parameters.Width}x{parameters.Height} fps {parameters.FramesPerSecond} frames {parameters.Frames}"
            )
        );
    }

    private void StreamBusy(BusyReason reason, HostConnection connection, ControlStream stream)
    {
        int n = MediaWriter.WriteRecord(_mediaOut, RecordKind.StreamBusy, reason);
        stream.Enqueue(RecordKind.StreamBusy, _mediaOut.AsSpan(RecordHeaderBytes, n - RecordHeaderBytes));
        _log.WriteLine(string.Create(CultureInfo.InvariantCulture, $"busy {(int)reason} peer {connection.PeerText}"));
    }

    private void Flush(HostConnection connection, ControlStream stream)
    {
        long now = _clock.Now;
        while (stream.TryWrite(now, _mediaOut, out int n))
        {
            connection.Send(_mediaOut.AsSpan(0, n));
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
            ProbeReply(message, _receivedAt, connection);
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

    private void Hello(uint id, StreamParameters parameters, SocketAddress from, HostConnection connection)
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
                Accept(active.Id, active.Parameters, connection);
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
        SocketAddress peer = connection.Peer!;
        try
        {
            status = link.Start(
                new CaptureFormat(parameters.Width, parameters.Height, parameters.FramesPerSecond),
                parameters.Frames,
                parameters.FrameBytes
            );
            if (status == MediaStartStatus.Ok)
            {
                Accept(id, parameters, connection);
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
        PollMedia();
        PollControl();
        PollConnections();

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

            if (HasSession(connection))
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

    // The media session's timed rules (spec section 7): any opened datagram is liveness until the stream has ended;
    // then StreamEnd goes on the control stream, and the connection closes 2 s after the client acknowledged it.
    private void PollMedia()
    {
        if (_media is not { } active)
        {
            return;
        }

        if (active.Failure is not null)
        {
            // CloseMedia rethrows the sender's failure.
            CloseMedia("stopped", stopping: false);
            return;
        }

        if (!_priorityPrinted && active.Priority is { } priority)
        {
            _priorityPrinted = true;
            _log.WriteLine(priority == SchedulingResult.Raised ? "media priority raised" : "media priority not-permitted");
        }

        if (active.TryTakeRateChange(out RateChange change))
        {
            _log.WriteLine(string.Create(CultureInfo.InvariantCulture, $"rate {change.Kbps} reason {ReasonText(change.Reason)}"));
        }

        HostConnection connection = active.Connection;
        ControlStream stream = connection.OpenControl(_clock.Frequency);
        long now = _clock.Now;
        if (!active.EndEnqueued)
        {
            if (_mediaEnded is null && active.TryTakeEnded(out StreamEnded taken))
            {
                _mediaEnded = taken;
            }

            // The record waits while 64 of the host's control datagrams are unacknowledged.
            if (_mediaEnded is { } ended && EnqueueEnd(stream, ended))
            {
                active.EndEnqueued = true;
            }
        }

        active.ReportWorker(_log);
        if (!active.EndEnqueued)
        {
            if (now - connection.LastHeard >= IdleSeconds * _clock.Frequency)
            {
                CloseMedia("client-lost", stopping: false);
            }
        }
        else if (stream.AllAcknowledged)
        {
            active.EndAcknowledgedAt ??= now;
            if (now - active.EndAcknowledgedAt >= NoByeSeconds * _clock.Frequency)
            {
                CloseMedia("no-bye", stopping: false);
            }
        }
    }

    private bool EnqueueEnd(ControlStream stream, StreamEnded ended)
    {
        int n = MediaWriter.WriteRecord(
            _mediaOut,
            RecordKind.StreamEnd,
            ended.FramesSent,
            ended.RingDrops,
            ended.EncodeFailures,
            ended.CongestionSkips,
            ended.Reason
        );
        return stream.Enqueue(RecordKind.StreamEnd, _mediaOut.AsSpan(RecordHeaderBytes, n - RecordHeaderBytes));
    }

    // Every control stream's new records, resends and acks; a datagram unacknowledged for 10 s closes its connection.
    private void PollControl()
    {
        long now = _clock.Now;
        long due = long.MaxValue;
        foreach (HostConnection connection in _connections.Values)
        {
            if (connection.Control is not { } stream)
            {
                continue;
            }

            while (stream.TryWrite(now, _mediaOut, out int n))
            {
                connection.Send(_mediaOut.AsSpan(0, n));
            }

            if (stream.TimedOut(now))
            {
                _closing.Add(connection);
            }
            else
            {
                due = Math.Min(due, stream.NextDue);
            }
        }

        _controlDue = due;
        foreach (HostConnection connection in _closing)
        {
            End(connection, EndReason.ControlTimeout.Identifier());
        }

        _closing.Clear();
    }

    private static string ReasonText(RateReason reason) =>
        reason switch
        {
            RateReason.Overuse => "overuse",
            RateReason.Underuse => "underuse",
            RateReason.Loss => "loss",
            _ => "increase",
        };

    private bool HasSession(HostConnection connection) =>
        ReferenceEquals(_session?.Connection, connection) || ReferenceEquals(_media?.Connection, connection);

    // A connection with a session closes only with its session, under the session's rules.
    private void PollConnections()
    {
        long now = _clock.Now;
        foreach (HostConnection connection in _connections.Values)
        {
            if (!HasSession(connection) && now - connection.LastHeard >= IdleSeconds * _clock.Frequency)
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

    // As Close, for the media session. stopping: one StreamEnd with reason stopped goes out and no Bye is awaited.
    private void CloseMedia(string end, bool stopping)
    {
        MediaSession active = _media!;
        _media = null;
        _mediaEnded = null;
        HostConnection connection = active.Connection;
        ExceptionDispatchInfo? failure = active.Failure;
        string ended = failure is null ? end : "stopped";
        try
        {
            StreamEnded counts = active.Halt();
            if (stopping && !active.EndEnqueued && connection.Control is { } stream && EnqueueEnd(stream, counts))
            {
                Flush(connection, stream);
            }

            active.Report(ended, _mediaRejected, _log);
        }
        catch when (active.Failure is not null) { }
        finally
        {
            connection.Media = null;
            active.Dispose();
            CloseConnection(connection, ended);
        }

        (failure ?? active.Failure)?.Throw();
    }

    private void End(HostConnection connection, string end)
    {
        if (ReferenceEquals(_session?.Connection, connection))
        {
            Close(end, stopping: false);
        }
        else if (ReferenceEquals(_media?.Connection, connection))
        {
            CloseMedia(end, stopping: false);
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

    private void Accept(uint id, StreamParameters parameters, HostConnection connection)
    {
        int n = SkeletonWriter.WriteAccept(_control, id, parameters);
        connection.Send(_control.AsSpan(0, n));
    }

    private void ProbeReply(in SkeletonMessage probe, long receivedAt, HostConnection connection)
    {
        ulong t2 = (ulong)Nanoseconds.FromTicks(receivedAt, _clock.Frequency);
        ulong t3 = (ulong)Nanoseconds.FromTicks(_clock.Now, _clock.Frequency);
        int n = SkeletonWriter.WriteProbeReply(_control, probe.Session, probe.ProbeSequence, probe.T1, t2, t3);
        connection.Send(_control.AsSpan(0, n));
    }

    private void Busy(uint id, BusyReason reason, SocketAddress to, HostConnection connection)
    {
        int n = SkeletonWriter.WriteBusy(_control, id, reason);
        connection.Send(_control.AsSpan(0, n));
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
