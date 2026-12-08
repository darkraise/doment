using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Transport;
using Doment.Protocol.Media;
using Doment.Protocol.Secure;
using Doment.Simulation;

namespace Doment.Host.Tests;

// A client written from ClientHandshake and the record layer, with no ClientSession: it records every datagram it sends
// and receives, so that tests can replay, change or resend them.
internal sealed class SecureRawClient : IDisposable
{
    private readonly IDatagramSocket _socket;
    private readonly SocketAddress _host;
    private readonly SocketAddress _from;
    private readonly ClientHandshake _handshake;
    private readonly bool _ownsSocket;
    private static readonly TimeSpan ControlSlice = TimeSpan.FromMilliseconds(5);

    private readonly byte[] _buffer = new byte[SecureLimits.MaxDatagram * 2];
    private readonly byte[] _media = new byte[SecureLimits.MaxDatagram];
    private readonly byte[] _control = new byte[MediaLimits.MaxPlaintext];
    private readonly byte[] _record = new byte[MediaLimits.MaxPlaintext];
    private readonly byte[] _report = new byte[MediaLimits.MaxPlaintext];
    private readonly FeedbackBuilder _feedback = new(Stopwatch.Frequency);
    private uint? _newestFrame;
    private SessionKeys? _keys;
    private RecordSealer? _sealer;

    // With ownsSocket false, Dispose leaves the socket open, so that a new connection can follow on the same address.
    public SecureRawClient(
        IDatagramSocket socket,
        SocketAddress host,
        ReadOnlyMemory<byte> hostKey,
        IDeviceKey? key = null,
        bool ownsSocket = true
    )
    {
        _socket = socket;
        _ownsSocket = ownsSocket;
        _host = host;
        _from = new SocketAddress(socket.LocalAddress.Family);
        if (key is null)
        {
            new SimulatedKeyStore().Open(out key);
        }

        Key = key!;
        _handshake = new ClientHandshake(Key, hostKey);
    }

    public IDeviceKey Key { get; }

    public PairedEntry Entry => new(Key.Id, "client", Key.PublicKey.ToArray(), DateTimeOffset.UnixEpoch, null);

    public uint ConnectionId => Keys.ConnectionId;

    public byte[]? ClientHello { get; private set; }

    public byte[]? HostHello { get; private set; }

    public byte[]? ClientFinish { get; private set; }

    // Every datagram this client sent, in order.
    public List<byte[]> Sent { get; } = [];

    // Every datagram this client received, in order.
    public List<byte[]> Received { get; } = [];

    // This client's side of the control stream, on the system clock.
    public ControlStream Control { get; } = new(Stopwatch.Frequency);

    // False: a Control datagram from the host is returned but not given to the stream, so nothing is acknowledged.
    public bool Acknowledges { get; set; } = true;

    // True: TryReceiveMedia reports what arrives in Feedback, as a client that plays the stream does. Without it the
    // host takes every packet for lost and lowers its rate.
    public bool Reports { get; set; }

    // The packet number of the datagram TryReceiveMedia returned last.
    public ulong PacketNumber { get; private set; }

    // Every opened plaintext TryReceiveMedia met that is not a media-format message (Closed, Denied), in order.
    public List<byte[]> Other { get; } = [];

    private SessionKeys Keys => _keys ?? throw new InvalidOperationException("no HostHello has been accepted");

    public byte[] SendClientHello() => SendClientHello(default);

    public byte[] SendClientHello(ReadOnlySpan<byte> token)
    {
        int length = _handshake.WriteClientHello(_buffer, token);
        ClientHello = _buffer.AsSpan(0, length).ToArray();
        SendRaw(ClientHello);
        return ClientHello;
    }

    // Sends ClientHello and, once a HostHello opens and verifies, ClientFinish.
    public HostHelloResult Handshake(TimeSpan timeout)
    {
        SendClientHello();
        if (!TryReceiveRaw(timeout, out byte[]? hostHello))
        {
            return HostHelloResult.NotOpened;
        }

        HostHello = hostHello;
        return Finish(hostHello!);
    }

    // As Handshake, but skips datagrams left over from an earlier connection on the same socket until a HostHello.
    public HostHelloResult Connect(TimeSpan timeout)
    {
        SendClientHello();
        var watch = Stopwatch.StartNew();
        while (TryReceiveRaw(timeout - watch.Elapsed, out byte[]? datagram))
        {
            if (
                SecureParser.Parse(datagram, out SecureMessage message) == SecureRejection.None
                && message.Type == SecureType.HostHello
            )
            {
                HostHello = datagram;
                return Finish(datagram!);
            }
        }

        return HostHelloResult.NotOpened;
    }

    public HostHelloResult Finish(byte[] hostHello)
    {
        var finish = new byte[SecureLimits.MaxDatagram];
        HostHelloResult result = _handshake.OnHostHello(hostHello, finish, out int length, out _);
        if (result == HostHelloResult.Accepted)
        {
            _keys = _handshake.Keys;
            _sealer = _keys.Send.NewSealer();
            ClientFinish = finish.AsSpan(0, length).ToArray();
            SendRaw(ClientFinish);
        }

        return result;
    }

    public bool OpenRefused(ReadOnlySpan<byte> datagram, out byte reason) => _handshake.OpenRefused(datagram, out reason);

    public byte[] Seal(ReadOnlySpan<byte> plaintext)
    {
        var datagram = new byte[SecureLimits.MaxDatagram];
        int length = _sealer!.Seal(Keys.ConnectionId, plaintext, datagram);
        return datagram.AsSpan(0, length).ToArray();
    }

    public void Send(ReadOnlySpan<byte> plaintext) => SendRaw(Seal(plaintext));

    public OpenStatus Open(ReadOnlySpan<byte> datagram, Span<byte> plaintext, out int length)
    {
        if (_keys is null)
        {
            length = 0;
            return OpenStatus.Failed;
        }

        return _keys.Receive.Open(datagram, plaintext, out length);
    }

    // Enqueues the record on the control stream and sends what the stream has due.
    public void SendRecord(RecordKind kind, ReadOnlySpan<byte> body)
    {
        if (!Control.Enqueue(kind, body))
        {
            throw new InvalidOperationException("64 control datagrams are unacknowledged");
        }

        PumpControl();
    }

    public void Request(in StreamParameters parameters)
    {
        int length = MediaWriter.WriteRecord(_record, RecordKind.StreamRequest, parameters);
        SendRecord(RecordKind.StreamRequest, _record.AsSpan(3, length - 3));
    }

    // The next record the host's control stream delivers; whatever else arrives before it is dropped.
    public bool TryReceiveRecord(TimeSpan timeout, out ControlRecord record)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            if (Control.TryTakeRecord(_record, out _, out int length))
            {
                var reader = new RecordReader(_record.AsSpan(0, length));
                if (reader.Next(out record, out bool done) == MediaRejection.None && !done)
                {
                    return true;
                }

                continue;
            }

            if (!TryReceiveMedia(timeout - watch.Elapsed, out _))
            {
                record = default;
                return false;
            }
        }
    }

    // Requests a stream, then reads what the host sends until its StreamEnd record, reporting arrivals in Feedback and
    // sending a Keepalive every 500 ms. midStream runs once, after the fifth frame's first Media packet.
    public Streamed Stream(StreamParameters parameters, Action? midStream = null, bool bye = true, TimeSpan? timeout = null)
    {
        var keepalive = new byte[MediaLimits.MaxPlaintext];
        Reports = true;
        Request(parameters);
        int accepts = 0;
        var packets = new Dictionary<uint, int>();
        long keepaliveAt = Stopwatch.GetTimestamp();
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < (timeout ?? TimeSpan.FromSeconds(20)))
        {
            if (Stopwatch.GetElapsedTime(keepaliveAt) >= TimeSpan.FromMilliseconds(500))
            {
                Send(keepalive.AsSpan(0, MediaWriter.WriteKeepalive(keepalive)));
                keepaliveAt = Stopwatch.GetTimestamp();
            }

            if (!TryReceiveMedia(TimeSpan.FromMilliseconds(100), out MediaMessage message))
            {
                continue;
            }

            if (message.Type == MediaType.Media)
            {
                packets[message.Frame] = packets.GetValueOrDefault(message.Frame) + 1;
                if (packets.Count == 5 && midStream is not null)
                {
                    midStream();
                    midStream = null;
                }

                continue;
            }

            while (message.Type == MediaType.Control && Control.TryTakeRecord(_record, out _, out int length))
            {
                var reader = new RecordReader(_record.AsSpan(0, length));
                if (reader.Next(out ControlRecord record, out bool done) != MediaRejection.None || done)
                {
                    continue;
                }

                accepts += record.Kind == RecordKind.StreamAccept ? 1 : 0;
                if (record.Kind == RecordKind.StreamEnd)
                {
                    if (bye)
                    {
                        SendRecord(RecordKind.Bye, default);
                    }

                    return new Streamed(accepts, packets, record.FramesSent, record.End);
                }
            }
        }

        Assert.Fail("no StreamEnd within the stream's time");
        return null!;
    }

    // New records, resends and acks of the control stream that are due now.
    public void PumpControl()
    {
        while (Control.TryWrite(Stopwatch.GetTimestamp(), _control, out int length))
        {
            Send(_control.AsSpan(0, length));
        }
    }

    // The next datagram from the host that opens and parses as a media-format message, over a private buffer the next
    // call overwrites. A Control message has been given to the control stream, whose due datagrams go out while this
    // waits.
    public bool TryReceiveMedia(TimeSpan timeout, out MediaMessage message)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            PumpControl();
            SendFeedback();
            TimeSpan remaining = timeout - watch.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                message = default;
                return false;
            }

            if (
                !TryReceiveRaw(remaining < ControlSlice ? remaining : ControlSlice, out byte[]? datagram)
                || _keys is null
                || _keys.Receive.Open(datagram, _media, out int length) != OpenStatus.Opened
            )
            {
                continue;
            }

            if (MediaParser.Parse(_media.AsSpan(0, length), out message) != MediaRejection.None)
            {
                Other.Add(_media.AsSpan(0, length).ToArray());
                continue;
            }

            PacketNumber = BinaryPrimitives.ReadUInt64BigEndian(datagram.AsSpan(SecureLimits.SealedHeaderBytes - sizeof(ulong)));
            if (Reports)
            {
                _feedback.Arrived(PacketNumber, Stopwatch.GetTimestamp());
                _newestFrame = message.Type == MediaType.Media ? message.Frame : _newestFrame;
            }

            if (message.Type == MediaType.Control && Acknowledges)
            {
                Control.OnControl(message, Stopwatch.GetTimestamp());
                PumpControl();
            }

            return true;
        }
    }

    private void SendFeedback()
    {
        if (!Reports || _keys is null)
        {
            return;
        }

        _feedback.SetLossTimer(Stopwatch.Frequency / 20);
        _feedback.SetNewestDecoded(_newestFrame);
        while (_feedback.TryWrite(Stopwatch.GetTimestamp(), _report, out int length))
        {
            Send(_report.AsSpan(0, length));
        }
    }

    public void SendRaw(ReadOnlySpan<byte> datagram)
    {
        Sent.Add(datagram.ToArray());
        _socket.Send(datagram, _host);
    }

    // Receives until a datagram from the host opens under this connection's keys; others are kept in Received.
    public bool TryReceive(Span<byte> plaintext, TimeSpan timeout, out int length)
    {
        var watch = Stopwatch.StartNew();
        while (TryReceiveRaw(timeout - watch.Elapsed, out byte[]? datagram))
        {
            if (_keys is not null && _keys.Receive.Open(datagram, plaintext, out length) == OpenStatus.Opened)
            {
                return true;
            }
        }

        length = 0;
        return false;
    }

    public bool TryReceiveRaw(TimeSpan timeout, out byte[]? datagram)
    {
        var watch = Stopwatch.StartNew();
        while (timeout - watch.Elapsed is { Ticks: > 0 } remaining)
        {
            if (_socket.TryReceive(_buffer, _from, remaining, out int length) && _from.Equals(_host))
            {
                datagram = _buffer.AsSpan(0, length).ToArray();
                Received.Add(datagram);
                return true;
            }
        }

        datagram = null;
        return false;
    }

    public void Dispose()
    {
        _sealer?.Dispose();
        _keys?.Dispose();
        _handshake.Dispose();
        if (_ownsSocket)
        {
            _socket.Dispose();
        }
    }
}

// What SecureRawClient.Stream saw: the StreamAccept records, the Media packets of each frame and the StreamEnd.
internal sealed record Streamed(int Accepts, Dictionary<uint, int> Packets, uint FramesSent, EndReason End);
