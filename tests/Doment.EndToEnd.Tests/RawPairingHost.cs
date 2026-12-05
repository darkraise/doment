using System.Net;
using System.Runtime.Versioning;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Transport;
using Doment.Protocol.Secure;

namespace Doment.EndToEnd.Tests;

// A pairing host inside the test process: a PairingResponder over loopback UDP with a KeyFileStore key, answering
// at once as an operator who accepts. Each new pairing id starts a new pairing. Not accepting: every PairHello gets
// PairRefused 1.
[UnsupportedOSPlatform("windows")]
public sealed class RawPairingHost : IDisposable
{
    private readonly UdpDatagramSocket _socket;
    private readonly IDeviceKey _key;
    private readonly bool _accepting;
    private readonly byte[] _name;
    private readonly Thread _receiver;
    private readonly Lock _gate = new();
    private PairingResponder? _responder;
    private SocketAddress? _client;
    private volatile bool _disposed;
    private int? _code;
    private PairedPeer? _paired;

    public RawPairingHost(string stateDirectory, bool accepting)
    {
        KeyStoreResult opened = new KeyFileStore(stateDirectory).Open(out IDeviceKey? key);
        if (opened.Status != KeyStoreStatus.Ok)
        {
            throw new InvalidOperationException($"host key: {opened.Status} {opened.Path} {opened.Detail}");
        }

        _key = key!;
        _accepting = accepting;
        _name = DeviceName.FromText(Name);
        _socket = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        Port = ((IPEndPoint)new IPEndPoint(IPAddress.Any, 0).Create(_socket.LocalAddress)).Port;
        _receiver = new Thread(Receive) { IsBackground = true };
        _receiver.Start();
    }

    public int Port { get; }

    public DeviceId Id => _key.Id;

    public string Name { get; } = "test host";

    // The code of the last pairing that reached PairReveal.
    public int? Code
    {
        get
        {
            lock (_gate)
            {
                return _code;
            }
        }
    }

    // The client of the last pairing that reached PairDone.
    public PairedPeer? Client
    {
        get
        {
            lock (_gate)
            {
                return _paired;
            }
        }
    }

    // Runs on the receive thread after a valid PairConfirm and before PairDone is sent.
    public Action? BeforeDone { get; set; }

    public void Dispose()
    {
        _disposed = true;
        _receiver.Join();
        _responder?.Dispose();
        _socket.Dispose();
        _key.Dispose();
    }

    private void Receive()
    {
        var buffer = new byte[SecureLimits.MaxDatagram * 2];
        var reply = new byte[SecureLimits.MaxDatagram];
        var from = new SocketAddress(System.Net.Sockets.AddressFamily.InterNetwork);
        while (!_disposed)
        {
            if (!_socket.TryReceive(buffer, from, TimeSpan.FromMilliseconds(20), out int length))
            {
                continue;
            }

            ReadOnlySpan<byte> datagram = buffer.AsSpan(0, length);
            if (SecureParser.Parse(datagram, out SecureMessage message) != SecureRejection.None)
            {
                continue;
            }

            if (message.Type == SecureType.PairHello && !_accepting)
            {
                _socket.Send(reply.AsSpan(0, SecureWriter.WritePairRefused(reply, message.PairingId, 1)), from);
                continue;
            }

            if (
                message.Type == SecureType.PairHello
                && (_responder is null || !message.PairingId.SequenceEqual(_responder.PairingId))
            )
            {
                _responder?.Dispose();
                _responder = new PairingResponder(_key, _name);
                _client = new SocketAddress(from.Family, from.Size);
                from.Buffer.CopyTo(_client.Buffer);
            }

            if (_responder is null || !from.Equals(_client))
            {
                continue;
            }

            Answer(_responder, datagram, message.Type, reply);
        }
    }

    private void Answer(PairingResponder responder, ReadOnlySpan<byte> datagram, SecureType type, byte[] reply)
    {
        int length = 0;
        switch (type)
        {
            case SecureType.PairHello:
                responder.OnHello(datagram, reply, out length);
                break;

            case SecureType.PairNonce:
                if (responder.OnNonce(datagram, reply, out length, out int code) == PairStep.Continue)
                {
                    lock (_gate)
                    {
                        _code = code;
                    }
                }

                break;

            case SecureType.PairConfirm:
                PairStep step = responder.OnConfirm(datagram, out PairedPeer? client);
                if (step == PairStep.Done)
                {
                    BeforeDone?.Invoke();
                    lock (_gate)
                    {
                        _paired = client;
                    }
                }

                if (step is PairStep.Done or PairStep.Repeat)
                {
                    length = responder.WriteDone(reply);
                }

                break;

            default:
                break;
        }

        if (length > 0)
        {
            _socket.Send(reply.AsSpan(0, length), _client!);
        }
    }
}
