using System.Diagnostics;
using System.Net;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Transport;
using Doment.Protocol.Secure;
using Doment.Protocol.Skeleton;
using Doment.Simulation;

namespace Doment.Client.Tests;

// A host written from HostHandshake and the record layer, with no HostEndpoint: tests drive each step, so that they
// can answer, drop, change or forge what a host sends. A receive thread records every datagram from the client.
internal sealed class SecureRawHost : IDisposable
{
    public const uint ConnectionId = 0x0c0c0c0c;

    private readonly IDatagramSocket _socket;
    private readonly SocketAddress _client;
    private readonly Lock _gate = new();
    private readonly List<byte[]> _received = [];
    private readonly Thread _receiver;
    private readonly byte[] _buffer = new byte[SecureLimits.MaxDatagram * 2];
    private readonly byte[] _plaintext = new byte[SecureLimits.MaxDatagram];
    private HostHandshake? _pending;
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

    // Opens the client's sealed datagrams in order and returns the session of the first Hello.
    public uint SealedHello()
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            byte[][] sealedDatagrams = [.. Received().Where(d => IsType(d, SecureType.Sealed))];
            for (; _opened < sealedDatagrams.Length; _opened++)
            {
                OpenStatus status = _keys!.Receive.Open(sealedDatagrams[_opened], _plaintext, out int length);
                if (
                    status == OpenStatus.Opened
                    && SkeletonParser.Parse(_plaintext.AsSpan(0, length), out SkeletonMessage message) == Rejection.None
                    && message.Type == MessageType.Hello
                )
                {
                    _opened++;
                    return message.Session;
                }
            }

            Assert.True(watch.Elapsed < SecureSessionTests.Generous, "no sealed Hello from the client");
            Thread.Sleep(5);
        }
    }

    public void Sealed(ReadOnlySpan<byte> plaintext)
    {
        var datagram = new byte[SecureLimits.MaxDatagram];
        int length = _sealer!.Seal(ConnectionId, plaintext, datagram);
        Raw(datagram.AsSpan(0, length));
    }

    public void Accept(uint session, StreamParameters parameters)
    {
        var plaintext = new byte[SkeletonLimits.MaxDatagram];
        Sealed(plaintext.AsSpan(0, SkeletonWriter.WriteAccept(plaintext, session, parameters)));
    }

    public void Frame(uint session, uint number, StreamParameters parameters)
    {
        var frame = new byte[parameters.FrameBytes];
        SyntheticPattern.Fill(number, parameters.Width, parameters.Height, frame);
        var plaintext = new byte[SkeletonLimits.MaxDatagram];
        for (int i = 0; i < Fragmenter.Count(frame.Length); i++)
        {
            Sealed(plaintext.AsSpan(0, Fragmenter.Write(plaintext, session, number, frame, i)));
        }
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

            lock (_gate)
            {
                _received.Add(datagram);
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
