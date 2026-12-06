using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Transport;
using Doment.Protocol.Secure;

namespace Doment.EndToEnd.Tests;

// The device key of a paired state directory, which a raw peer in the test process uses to run a real handshake with
// doment or doment-agent. Loading an existing key takes no lock, so a running process may hold the directory.
[UnsupportedOSPlatform("windows")]
internal static class StateKey
{
    public static IDeviceKey Load(string stateDirectory)
    {
        KeyStoreResult opened = new KeyFileStore(stateDirectory).Open(out IDeviceKey? key);
        if (opened.Status != KeyStoreStatus.Ok)
        {
            throw new InvalidOperationException($"{opened.Path}: {opened.Detail ?? opened.Status.ToString()}");
        }

        return key!;
    }

    public static string Display(string stateDirectory)
    {
        using IDeviceKey key = Load(stateDirectory);
        return key.Id.Display;
    }
}

// A host on loopback UDP written from HostHandshake and the record layer, in the place of doment-agent: it answers one
// client's handshake with the agent's key and opens and seals that connection's datagrams.
[UnsupportedOSPlatform("windows")]
internal sealed class SecureUdpHost : IDisposable
{
    private readonly UdpDatagramSocket _socket = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly IDeviceKey _key;
    private readonly byte[] _buffer = new byte[SecureLimits.MaxDatagram * 2];
    private readonly byte[] _send = new byte[SecureLimits.MaxDatagram];
    private readonly SocketAddress _from = new(AddressFamily.InterNetwork);
    private SocketAddress? _client;
    private HostHandshake? _pending;
    private byte[]? _clientHello;
    private byte[]? _hostHello;
    private SessionKeys? _keys;
    private RecordSealer? _sealer;

    public SecureUdpHost(string agentState)
    {
        _key = StateKey.Load(agentState);
        Port = ((IPEndPoint)new IPEndPoint(IPAddress.Loopback, 0).Create(_socket.LocalAddress)).Port;
    }

    public int Port { get; }

    // Answers the handshake on the way and returns the next sealed datagram from the client that opens.
    public bool TryReceive(Span<byte> plaintext, TimeSpan timeout, out int length)
    {
        var watch = Stopwatch.StartNew();
        while (timeout - watch.Elapsed is { Ticks: > 0 } remaining)
        {
            if (
                !_socket.TryReceive(_buffer, _from, remaining, out int received)
                || (_client is not null && !_from.Equals(_client))
            )
            {
                continue;
            }

            ReadOnlySpan<byte> datagram = _buffer.AsSpan(0, received);
            if (SecureParser.Parse(datagram, out SecureMessage message) != SecureRejection.None)
            {
                continue;
            }

            switch (message.Type)
            {
                case SecureType.ClientHello:
                    Hello(datagram);
                    break;

                case SecureType.ClientFinish when _keys is null && _pending is not null:
                    if (_pending.Finish(datagram, out _) == HandshakeStatus.Ok)
                    {
                        _keys = _pending.TakeKeys();
                        _sealer = _keys.Send.NewSealer();
                    }

                    break;

                case SecureType.Sealed when _keys is not null:
                    if (_keys.Receive.Open(datagram, plaintext, out length) == OpenStatus.Opened)
                    {
                        return true;
                    }

                    break;

                default:
                    break;
            }
        }

        length = 0;
        return false;
    }

    public void Send(ReadOnlySpan<byte> plaintext)
    {
        int length = _sealer!.Seal(_keys!.ConnectionId, plaintext, _send);
        _socket.Send(_send.AsSpan(0, length), _client!);
    }

    public void Dispose()
    {
        _sealer?.Dispose();
        _keys?.Dispose();
        _pending?.Dispose();
        _key.Dispose();
        _socket.Dispose();
    }

    // The same HostHello again for a repeated ClientHello, as the spec requires of a host.
    private void Hello(ReadOnlySpan<byte> clientHello)
    {
        if (_clientHello is null || !clientHello.SequenceEqual(_clientHello))
        {
            if (_keys is not null)
            {
                return;
            }

            _pending?.Dispose();
            HandshakeStatus status = HostHandshake.Start(
                _key,
                clientHello,
                HostHandshake.NewConnectionId(),
                _send,
                out int length,
                out _pending
            );
            if (status != HandshakeStatus.Ok)
            {
                return;
            }

            _client ??= HostCopy(_from);
            _clientHello = clientHello.ToArray();
            _hostHello = _send[..length];
        }

        _socket.Send(_hostHello, _client!);
    }

    private static SocketAddress HostCopy(SocketAddress address)
    {
        var copy = new SocketAddress(address.Family, address.Size);
        address.Buffer.CopyTo(copy.Buffer);
        return copy;
    }
}

// A client on loopback UDP written from ClientHandshake and the record layer, in the place of doment connect: it runs
// the handshake with the client's key, pinning the agent's key, and seals and opens what the test sends and receives.
[UnsupportedOSPlatform("windows")]
internal sealed class SecureUdpClient : IDisposable
{
    private readonly UdpDatagramSocket _socket = UdpDatagramSocket.Open(null);
    private readonly SocketAddress _host;
    private readonly SocketAddress _from = new(AddressFamily.InterNetwork);
    private readonly IDeviceKey _key;
    private readonly ClientHandshake _handshake;
    private readonly byte[] _buffer = new byte[SecureLimits.MaxDatagram * 2];
    private readonly byte[] _send = new byte[SecureLimits.MaxDatagram];
    private SessionKeys? _keys;
    private RecordSealer? _sealer;

    public SecureUdpClient(string clientState, string agentState, int port)
    {
        _host = new IPEndPoint(IPAddress.Loopback, port).Serialize();
        _key = StateKey.Load(clientState);
        using IDeviceKey agent = StateKey.Load(agentState);
        _handshake = new ClientHandshake(_key, agent.PublicKey.ToArray());
    }

    // Sends ClientHello every 200 ms until a HostHello is accepted, then ClientFinish.
    public void Connect(TimeSpan timeout)
    {
        int helloLength = _handshake.WriteClientHello(_send, default);
        byte[] hello = _send[..helloLength];
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            _socket.Send(hello, _host);
            var attempt = Stopwatch.StartNew();
            while (attempt.Elapsed < TimeSpan.FromMilliseconds(200))
            {
                if (
                    _socket.TryReceive(_buffer, _from, TimeSpan.FromMilliseconds(200) - attempt.Elapsed, out int length)
                    && _from.Equals(_host)
                    && _handshake.OnHostHello(_buffer.AsSpan(0, length), _send, out int finishLength, out _)
                        == HostHelloResult.Accepted
                )
                {
                    _keys = _handshake.Keys;
                    _sealer = _keys.Send.NewSealer();
                    _socket.Send(_send.AsSpan(0, finishLength), _host);
                    return;
                }
            }
        }

        throw new TimeoutException($"no HostHello accepted within {timeout}");
    }

    public void Send(ReadOnlySpan<byte> plaintext)
    {
        int length = _sealer!.Seal(_keys!.ConnectionId, plaintext, _send);
        _socket.Send(_send.AsSpan(0, length), _host);
    }

    // Receives until a datagram from the host opens.
    public bool TryReceive(Span<byte> plaintext, TimeSpan timeout, out int length)
    {
        var watch = Stopwatch.StartNew();
        while (timeout - watch.Elapsed is { Ticks: > 0 } remaining)
        {
            if (
                _socket.TryReceive(_buffer, _from, remaining, out int received)
                && _from.Equals(_host)
                && _keys!.Receive.Open(_buffer.AsSpan(0, received), plaintext, out length) == OpenStatus.Opened
            )
            {
                return true;
            }
        }

        length = 0;
        return false;
    }

    public void Dispose()
    {
        _sealer?.Dispose();
        _keys?.Dispose();
        _handshake.Dispose();
        _key.Dispose();
        _socket.Dispose();
    }
}

// Spec section 12: in a bench scenario the agent node starts a retrying doment-agent pair --yes in the background and
// then execs listen; the client node waits for the agent's waiting line, pairs, then connects. Both keep their state in
// st, in the node's working directory.
internal static class PairedNodes
{
    private const string AgentPair =
        "(i=0; until doment-agent pair --yes --state-dir st; [ \"$?\" -ne 1 ]; do i=$((i + 1)); [ \"$i\" -ge 200 ] && exit 9; "
        + "sleep 0.05; done) & ";

    public static string[] Agent(params string[] listenExtra) =>
        [
            "sh",
            "-c",
            AgentPair + "exec doment-agent listen --port 9300 --state-dir st" + string.Concat(listenExtra.Select(a => " " + a)),
        ];

    // connectArguments: everything after the destination.
    public static string ClientShell(string agentAddress, string connectArguments) =>
        "i=0; until grep -q 'waiting for a device' ../agent.log 2>/dev/null; do i=$((i + 1)); [ \"$i\" -ge 200 ] && exit 9; "
        + $"sleep 0.05; done; doment pair {agentAddress}:9300 --yes --state-dir st || exit $?; "
        + $"exec doment connect {agentAddress}:9300 {connectArguments} --state-dir st";

    public static string[] Client(string agentAddress, string connectArguments) =>
        ["sh", "-c", ClientShell(agentAddress, connectArguments)];
}
