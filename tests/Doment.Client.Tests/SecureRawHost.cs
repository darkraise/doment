using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.TestStream;
using Doment.Core.Transport;
using Doment.Core.Transport.ErrorCorrection;
using Doment.Protocol.Media;
using Doment.Protocol.Secure;
using Doment.Simulation;

namespace Doment.Client.Tests;

// Receives the plaintext of one sealed datagram from the client and the Stopwatch timestamp it arrived at.
internal delegate void PlaintextHandler(ReadOnlySpan<byte> plaintext, long at);

// A host written from HostHandshake and the record layer, with no HostEndpoint: tests drive each step, so that they
// can answer, drop, change or forge what a host sends. A receive thread records every datagram from the client.
internal sealed class SecureRawHost : IDisposable
{
    public const uint ConnectionId = 0x0c0c0c0c;
    public const int DeltaBytes = 3000;
    public const int KeyBytes = 6000;
    private const int RecordHeaderBytes = 3;
    private static readonly TimeSpan MediaSlice = TimeSpan.FromMilliseconds(5);

    private readonly IDatagramSocket _socket;
    private readonly SocketAddress _client;
    private readonly Lock _gate = new();
    private readonly Lock _crypto = new();
    private readonly List<byte[]> _received = [];
    private readonly Thread _receiver;
    private readonly byte[] _buffer = new byte[SecureLimits.MaxDatagram * 2];
    private readonly byte[] _plaintext = new byte[SecureLimits.MaxDatagram];
    private readonly BlockingCollection<(byte[] Plaintext, long At)> _media = [];
    private readonly byte[] _mediaIn = new byte[SecureLimits.MaxDatagram];
    private readonly byte[] _controlOut = new byte[MediaLimits.MaxPlaintext];
    private HostHandshake? _pending;
    private PlaintextHandler? _serve;
    private byte[]? _clientHello;
    private byte[]? _hostHello;
    private SessionKeys? _keys;
    private RecordSealer? _sealer;
    private int _opened;
    private volatile bool _disposed;
    private volatile bool _refuseHellos;

    public SecureRawHost(IDatagramSocket socket, SocketAddress client, IDeviceKey key)
    {
        _socket = socket;
        _client = client;
        Key = key;
        _receiver = new Thread(Receive) { IsBackground = true };
        _receiver.Start();
    }

    public IDeviceKey Key { get; }

    // While set, the receive thread answers every ClientHello with HelloRefused 1.
    public bool RefuseHellos
    {
        set => _refuseHellos = value;
    }

    // When set, the receive thread runs the handshake itself (a HostHello for each new ClientHello, the same one again for
    // a repeat, the keys at the first ClientFinish that finishes) and hands it the plaintext of each sealed datagram it
    // opens; SealedHello, which opens the same datagrams, is then not used.
    public PlaintextHandler Serve
    {
        set => Volatile.Write(ref _serve, value);
    }

    public List<byte[]> Received()
    {
        lock (_gate)
        {
            return [.. _received];
        }
    }

    public int Count(SecureType type) => Received().Count(d => IsType(d, type));

    public byte[] Expect(SecureType type, int nth = 1)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            byte[][] found = [.. Received().Where(d => IsType(d, type))];
            if (found.Length >= nth)
            {
                return found[nth - 1];
            }

            Assert.True(watch.Elapsed < SecureSessionTests.Generous, $"the host did not receive {type} #{nth}");
            Thread.Sleep(5);
        }
    }

    public void Raw(ReadOnlySpan<byte> datagram) => _socket.Send(datagram, _client);

    // Starts a handshake for this ClientHello and sends its HostHello, signed by signer (the host's key by default).
    public byte[] Start(byte[] clientHello, IDeviceKey? signer = null, bool send = true)
    {
        _pending?.Dispose();
        HandshakeStatus status = HostHandshake.Start(
            signer ?? Key,
            clientHello,
            ConnectionId,
            _buffer,
            out int length,
            out _pending
        );
        Assert.Equal(HandshakeStatus.Ok, status);
        byte[] hostHello = _buffer[..length];
        if (send)
        {
            Raw(hostHello);
        }

        return hostHello;
    }

    public void Finish(byte[] clientFinish)
    {
        Assert.Equal(HandshakeStatus.Ok, _pending!.Finish(clientFinish, out _));
    }

    public byte[] Refused()
    {
        int length = _pending!.WriteRefused(1, _buffer);
        return _buffer[..length];
    }

    public void HelloRefused() => Raw(_buffer.AsSpan(0, SecureWriter.WriteHelloRefused(_buffer, 1)));

    public void Retry(ReadOnlySpan<byte> token) => Raw(_buffer.AsSpan(0, SecureWriter.WriteRetry(_buffer, token)));

    // Runs the handshake to its keys: answers the first ClientHello and finishes on the first ClientFinish.
    public void Connect()
    {
        Start(Expect(SecureType.ClientHello));
        Finish(Expect(SecureType.ClientFinish));
        TakeKeys();
    }

    public void TakeKeys()
    {
        _keys = _pending!.TakeKeys();
        _sealer = _keys.Send.NewSealer();
    }

    // Opens the client's sealed datagrams in order up to the Control message that carries its StreamRequest, and
    // acknowledges it.
    public void SealedRequest()
    {
        var record = new byte[MediaLimits.MaxPlaintext];
        var watch = Stopwatch.StartNew();
        while (true)
        {
            byte[][] sealedDatagrams = [.. Received().Where(d => IsType(d, SecureType.Sealed))];
            for (; _opened < sealedDatagrams.Length; _opened++)
            {
                OpenStatus status = _keys!.Receive.Open(sealedDatagrams[_opened], _plaintext, out int length);
                if (
                    status != OpenStatus.Opened
                    || MediaParser.Parse(_plaintext.AsSpan(0, length), out MediaMessage message) != MediaRejection.None
                    || message.Type != MediaType.Control
                )
                {
                    continue;
                }

                Control.OnControl(message, Stopwatch.GetTimestamp());
                bool requested = false;
                while (Control.TryTakeRecord(record, out RecordKind kind, out _))
                {
                    requested |= kind == RecordKind.StreamRequest;
                }

                if (requested)
                {
                    _opened++;
                    PumpControl();
                    return;
                }
            }

            Assert.True(watch.Elapsed < SecureSessionTests.Generous, "no sealed StreamRequest from the client");
            Thread.Sleep(5);
        }
    }

    // The host's side of the control stream, for the media-format members below.
    public ControlStream Control { get; } = new(Stopwatch.Frequency);

    // The Stopwatch timestamp the message TryReceiveMedia returned last arrived at.
    public long ReceivedAt { get; private set; }

    // The receive thread runs the handshake and queues each opened plaintext for TryReceiveMedia.
    public void ServeMedia() => Serve = (plaintext, at) => _media.Add((plaintext.ToArray(), at));

    // Enqueues the record on the control stream and sends what the stream has due.
    public void SendRecord(RecordKind kind, ReadOnlySpan<byte> body)
    {
        if (!Control.Enqueue(kind, body))
        {
            throw new InvalidOperationException("64 control datagrams are unacknowledged");
        }

        PumpControl();
    }

    // New records, resends and acks of the control stream that are due now.
    public void PumpControl()
    {
        while (Control.TryWrite(Stopwatch.GetTimestamp(), _controlOut, out int length))
        {
            Sealed(_controlOut.AsSpan(0, length));
        }
    }

    // The next plaintext from the client that parses as a media-format message, over a private buffer the next call
    // overwrites. A Control message has been given to the control stream, whose due datagrams go out while this waits.
    public bool TryReceiveMedia(TimeSpan timeout, out MediaMessage message)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            PumpControl();
            TimeSpan remaining = timeout - watch.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                message = default;
                return false;
            }

            if (!_media.TryTake(out (byte[] Plaintext, long At) item, remaining < MediaSlice ? remaining : MediaSlice))
            {
                continue;
            }

            item.Plaintext.CopyTo(_mediaIn, 0);
            if (MediaParser.Parse(_mediaIn.AsSpan(0, item.Plaintext.Length), out message) != MediaRejection.None)
            {
                continue;
            }

            ReceivedAt = item.At;
            if (message.Type == MediaType.Control)
            {
                Control.OnControl(message, Stopwatch.GetTimestamp());
                PumpControl();
            }

            return true;
        }
    }

    public void Sealed(ReadOnlySpan<byte> plaintext)
    {
        var datagram = new byte[SecureLimits.MaxDatagram];
        lock (_crypto)
        {
            int length = _sealer!.Seal(ConnectionId, plaintext, datagram);
            Raw(datagram.AsSpan(0, length));
        }
    }

    public void Accept(StreamParameters parameters)
    {
        var record = new byte[MediaLimits.MaxPlaintext];
        int length = MediaWriter.WriteRecord(record, RecordKind.StreamAccept, parameters);
        SendRecord(RecordKind.StreamAccept, record.AsSpan(RecordHeaderBytes, length - RecordHeaderBytes));
    }

    public void Frame(
        uint number,
        int? corruptByte = null,
        FrameKind? kind = null,
        uint? reference = null,
        uint? headerReference = null,
        long captureNs = 0
    )
    {
        foreach (byte[] packet in FramePackets(number, corruptByte, kind, reference, headerReference, captureNs))
        {
            Sealed(packet);
        }
    }

    // The Media packets of one reference frame as the host's packetiser writes them: by default frame 0 a key frame,
    // every other a delta over the frame before it. The reference goes to the packetiser, which is the one the client's
    // recovery tracker reads; the header reference, by default the same, goes into the frame's own header.
    public static List<byte[]> FramePackets(
        uint number,
        int? corruptByte = null,
        FrameKind? kind = null,
        uint? reference = null,
        uint? headerReference = null,
        long captureNs = 0
    )
    {
        FrameKind frameKind = kind ?? (number == 0 ? FrameKind.Key : FrameKind.Delta);
        var frame = new byte[frameKind == FrameKind.Key ? KeyBytes : DeltaBytes];
        uint transportReference = reference ?? (number == 0 ? 0 : number - 1);
        ReferenceFrames.Write(number, headerReference ?? transportReference, frameKind, captureNs, frame);
        if (corruptByte is int at)
        {
            frame[at] ^= 0xFF;
        }

        var packetiser = new Packetiser(new ReedSolomon(), frame.Length);
        packetiser.Load(number, frame, frameKind, transportReference, 0.10, true);
        var plaintext = new byte[MediaLimits.MaxPlaintext];
        var packets = new List<byte[]>();
        while (packetiser.TryNext(plaintext, out int length))
        {
            packets.Add(plaintext[..length]);
        }

        return packets;
    }

    public void Closed()
    {
        var plaintext = new byte[SecureLimits.HeaderBytes + 1];
        Sealed(plaintext.AsSpan(0, SecureWriter.WriteClosed(plaintext, 1)));
    }

    public void Denied(byte channel)
    {
        var plaintext = new byte[SecureLimits.HeaderBytes + 1];
        Sealed(plaintext.AsSpan(0, SecureWriter.WriteDenied(plaintext, channel)));
    }

    public void Dispose()
    {
        _disposed = true;
        _receiver.Join();
        _sealer?.Dispose();
        _keys?.Dispose();
        _pending?.Dispose();
        _socket.Dispose();
        _media.Dispose();
    }

    public static bool IsType(ReadOnlySpan<byte> datagram, SecureType type) =>
        SecureParser.Parse(datagram, out SecureMessage message) == SecureRejection.None && message.Type == type;

    private void Receive()
    {
        var buffer = new byte[SecureLimits.MaxDatagram * 2];
        var reply = new byte[SecureLimits.HeaderBytes + 1];
        var from = new SocketAddress(_client.Family);
        while (!_disposed)
        {
            if (!_socket.TryReceive(buffer, from, TimeSpan.FromMilliseconds(20), out int length) || !from.Equals(_client))
            {
                continue;
            }

            byte[] datagram = buffer[..length];
            if (_refuseHellos && IsType(datagram, SecureType.ClientHello))
            {
                _socket.Send(reply.AsSpan(0, SecureWriter.WriteHelloRefused(reply, 1)), _client);
            }

            long at = Stopwatch.GetTimestamp();
            lock (_gate)
            {
                _received.Add(datagram);
            }

            if (Volatile.Read(ref _serve) is { } serve)
            {
                ServeOne(datagram, at, serve);
            }
        }
    }

    // On the receive thread, so it asserts nothing: a failed step leaves the client's own timers to report it.
    private void ServeOne(byte[] datagram, long at, PlaintextHandler serve)
    {
        lock (_crypto)
        {
            if (IsType(datagram, SecureType.ClientHello))
            {
                if (_clientHello is null || !datagram.AsSpan().SequenceEqual(_clientHello))
                {
                    // A new ClientHello is a new connection: the client's earlier one is over.
                    _sealer?.Dispose();
                    _sealer = null;
                    _keys?.Dispose();
                    _keys = null;
                    _pending?.Dispose();
                    _pending = null;
                    if (
                        HostHandshake.Start(Key, datagram, ConnectionId, _buffer, out int length, out _pending)
                        != HandshakeStatus.Ok
                    )
                    {
                        return;
                    }

                    _clientHello = datagram;
                    _hostHello = _buffer[..length];
                }

                Raw(_hostHello);
                return;
            }

            if (IsType(datagram, SecureType.ClientFinish))
            {
                if (_keys is null && _pending is not null && _pending.Finish(datagram, out _) == HandshakeStatus.Ok)
                {
                    TakeKeys();
                }

                return;
            }

            if (
                _keys is not null
                && IsType(datagram, SecureType.Sealed)
                && _keys.Receive.Open(datagram, _plaintext, out int opened) == OpenStatus.Opened
            )
            {
                serve(_plaintext.AsSpan(0, opened), at);
            }
        }
    }
}

// Signs content with one byte changed, so that a HostHello's signature covers another ClientHello.
internal sealed class TamperingKey(IDeviceKey inner, int changedByte) : IDeviceKey
{
    public DeviceId Id => inner.Id;

    public ReadOnlyMemory<byte> PublicKey => inner.PublicKey;

    public KeyStoreStatus Sign(ReadOnlySpan<byte> content, Span<byte> signature)
    {
        byte[] changed = content.ToArray();
        changed[changedByte] ^= 0x01;
        return inner.Sign(changed, signature);
    }

    public void Dispose() { }
}

// The socket of a raw host that seals: a test's Send is sealed on the connection the client opened, and TryReceive
// gives the plaintext the client sealed (SecureRawHost answers the handshake), so a test written against clear
// datagrams keeps its bytes.
internal sealed class SealedHostSocket : IDatagramSocket
{
    private readonly SecureRawHost _raw;
    private readonly SocketAddress _client;
    private readonly BlockingCollection<byte[]> _plaintexts = [];

    public SealedHostSocket(IDatagramSocket socket, SocketAddress client, IDeviceKey key)
    {
        LocalAddress = socket.LocalAddress;
        _client = client;
        _raw = new SecureRawHost(socket, client, key) { Serve = (plaintext, _) => _plaintexts.Add(plaintext.ToArray()) };
    }

    public SocketAddress LocalAddress { get; }

    public void Send(ReadOnlySpan<byte> datagram, SocketAddress to)
    {
        Assert.Equal(_client, to);
        _raw.Sealed(datagram);
    }

    public bool TryReceive(Span<byte> buffer, SocketAddress from, TimeSpan timeout, out int length)
    {
        if (!_plaintexts.TryTake(out byte[]? plaintext, timeout))
        {
            length = 0;
            return false;
        }

        plaintext.CopyTo(buffer);
        length = plaintext.Length;
        from.Size = _client.Size;
        _client.Buffer.CopyTo(from.Buffer);
        return true;
    }

    public void Dispose()
    {
        _raw.Dispose();
        _plaintexts.Dispose();
    }
}
